using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace BiliDesk.Helpers;

/// <summary>一个已定位的 MP4 盒子(偏移与本都是**数组内**下标)。</summary>
internal readonly record struct Mp4Box(string Type, int Offset, int Size, int Header);

/// <summary>文件里的一个顶层盒子。偏移用 long: 下载产物可能超过 2GB。</summary>
internal readonly record struct Mp4FileBox(string Type, long Offset, long Size, int Header);

/// <summary>MP4 读写共用的底层 IO: 定点读文件 / 大端整数 / **盒子枚举**。</summary>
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

    /// <summary>
    /// 枚举 <c>[start, end)</c> 里的**同级**盒子（8 字节头, <c>size==1</c> 时是 16 字节 largesize 头;
    /// <c>size==0</c> 按 ISO 视为"一直到 end"）。
    ///
    /// ★ 为什么统一在这里: 这个循环原是**三份**实现, 而且对同一件事的口径互相矛盾 ——
    ///   `DashRemuxer.Children` 会老老实实停下, `Mp4ChapterReader.ParseBoxes` 对 largesize
    ///   用 <c>checked((uint)...)</c> **抛 OverflowException**, `Mp4ChapterWriter.ParseBoxes`
    ///   则静默截断。而调用方全是在读"用户磁盘上的 mp4", 坏文件应该得到"没有这个 box",
    ///   不是崩在谁也想不到的 checked 上。现在只剩一条口径: **任何不一致都停止枚举**。
    /// ★ 单盒超过 2GB 也不收: 本函数用 int 表达偏移, 越过就停(调用方拿到的就到此为止)。
    /// </summary>
    public static List<Mp4Box> EnumerateBoxes(byte[] data, int start, int end)
    {
        var result = new List<Mp4Box>();
        if (start < 0) start = 0;
        if (end > data.Length) end = data.Length;

        var p = start;
        while (p + 8 <= end)
        {
            long size = ReadU32(data, p);
            var type = Encoding.ASCII.GetString(data, p + 4, 4);
            var header = 8;
            if (size == 1)
            {
                if (p + 16 > end) break;
                var large = ReadU64(data, p + 8);
                if (large > int.MaxValue) break;      // 单盒超过 2GB: 不在本函数能表达的范围内
                size = (long)large;
                header = 16;
            }
            else if (size == 0)
            {
                size = end - p;
            }
            if (size < header || p + size > end) break;
            result.Add(new Mp4Box(type, p, (int)size, header));
            p += (int)size;
        }
        return result;
    }

    /// <summary>
    /// 从**文件**枚举顶层盒子。与 <see cref="EnumerateBoxes"/> 同一套口径
    /// (任何不一致都停止、不抛), 区别只有偏移/长度用 long。
    ///
    /// ★ 这个循环原来也是三份: `DashRemuxer.TopLevelBoxes`、`Mp4ChapterReader.ReadTopLevel`、
    ///   `Mp4ChapterWriter.ReadTopLevel`。后两份都用 `checked((long)ReadU64(...))`,
    ///   头部声明超过 long.MaxValue 时会抛 OverflowException —— 而它俩的调用方
    ///   (章节读/写) 处理的是用户磁盘上的任意 mp4。
    /// ★ `Mp4ChapterWriter` 那份还漏报了 Header(largesize 盒会被当成 8 字节头),
    ///   于是 PatchBoxes 会把子盒起点算在盒头中间 —— 合并后顺带修上。
    /// </summary>
    public static List<Mp4FileBox> EnumerateTopLevelBoxes(FileStream fs)
    {
        var result = new List<Mp4FileBox>();
        var len = fs.Length;
        var hdr = new byte[16];
        long p = 0;
        while (p + 8 <= len)
        {
            fs.Position = p;
            if (!ReadExactly(fs, hdr, 0, 8)) break;
            long size = ReadU32(hdr, 0);
            var type = Encoding.ASCII.GetString(hdr, 4, 4);
            var header = 8;
            if (size == 1)
            {
                if (!ReadExactly(fs, hdr, 8, 8)) break;
                var large = ReadU64(hdr, 8);
                if (large > long.MaxValue) break;      // 单盒超过 long: 表达不了, 停在它之前
                size = (long)large;
                header = 16;
            }
            else if (size == 0)
            {
                size = len - p;
            }
            if (size < header || p + size > len) break;
            result.Add(new Mp4FileBox(type, p, size, header));
            p += size;
        }
        return result;
    }

    /// <summary>从路径枚举顶层盒子(自己开自己关)。</summary>
    public static List<Mp4FileBox> EnumerateTopLevelBoxes(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        return EnumerateTopLevelBoxes(fs);
    }

    private static bool ReadExactly(FileStream fs, byte[] buf, int offset, int count)
    {
        var got = 0;
        while (got < count)
        {
            var n = fs.Read(buf, offset + got, count - got);
            if (n <= 0) return false;
            got += n;
        }
        return true;
    }
}
