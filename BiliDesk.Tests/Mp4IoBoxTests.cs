using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// <see cref="Mp4Io.EnumerateBoxes"/> 的回归测试。
///
/// ★ 这个循环原本是**三份**实现（`DashRemuxer.Children`、`Mp4ChapterReader.ParseBoxes`、
///   `Mp4ChapterWriter.ParseBoxes`），而且对同一件事的口径互相矛盾：一个老老实实停，
///   一个对 largesize 用 `checked((uint)...)` 直接抛 `OverflowException`，一个静默截断。
///   调用方全在读"用户磁盘上的 mp4" —— 坏文件应该得到"没有这个 box"，不该崩在 checked 上。
///   合并后只剩一条口径：**任何不一致都停止枚举**，这组用例就是钉住这条。
/// </summary>
public class Mp4IoBoxTests
{
    /// <summary>拼一个 8 字节头的盒子（payload 只用来占长度，内容不重要）。</summary>
    private static byte[] Box(string type, int payloadLength, byte fill = 0)
    {
        var buf = new byte[8 + payloadLength];
        BinaryPrimitives.WriteUInt32BigEndian(buf, (uint)buf.Length);
        System.Text.Encoding.ASCII.GetBytes(type).CopyTo(buf, 4);
        for (var i = 8; i < buf.Length; i++) buf[i] = fill;
        return buf;
    }

    /// <summary>拼一个 16 字节 largesize 头的盒子。</summary>
    private static byte[] LargeBox(string type, long declaredSize, int payloadLength)
    {
        var buf = new byte[16 + payloadLength];
        BinaryPrimitives.WriteUInt32BigEndian(buf, 1);                 // size == 1 => largesize
        System.Text.Encoding.ASCII.GetBytes(type).CopyTo(buf, 4);
        BinaryPrimitives.WriteUInt64BigEndian(buf.AsSpan(8), (ulong)declaredSize);
        return buf;
    }

    private static byte[] Cat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    /// <summary>拼一个容器盒子（头 + 传入的 payload），用来造嵌套结构。</summary>
    private static byte[] Container(string type, byte[] payload)
    {
        var buf = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(buf, (uint)buf.Length);
        System.Text.Encoding.ASCII.GetBytes(type).CopyTo(buf, 4);
        payload.CopyTo(buf, 8);
        return buf;
    }

    [Fact]
    public void 普通盒子按顺序枚举()
    {
        var data = Cat(Box("ftyp", 8), Box("moov", 16), Box("mdat", 4));

        var boxes = Mp4Io.EnumerateBoxes(data, 0, data.Length);

        Assert.Equal(new[] { "ftyp", "moov", "mdat" }, boxes.Select(b => b.Type).ToArray());
        Assert.Equal(0, boxes[0].Offset);
        Assert.Equal(16, boxes[0].Size);          // 8 头 + 8 payload
        Assert.Equal(16, boxes[1].Offset);
        Assert.Equal(24, boxes[1].Size);
        Assert.All(boxes, b => Assert.Equal(8, b.Header));
    }

    [Fact]
    public void largesize头按16字节处理()
    {
        // 声明的长度就是盒子真实长度(16 头 + 8 payload)
        var large = LargeBox("mdat", 24, 8);
        var data = Cat(Box("ftyp", 0), large);

        var boxes = Mp4Io.EnumerateBoxes(data, 0, data.Length);

        Assert.Equal(2, boxes.Count);
        Assert.Equal("mdat", boxes[1].Type);
        Assert.Equal(16, boxes[1].Header);         // ★ 头长必须报 16, 子盒偏移靠它
        Assert.Equal(24, boxes[1].Size);
        Assert.Equal(8, boxes[1].Offset);
    }

    [Fact]
    public void largesize超过2GB时停止枚举而不是抛异常()
    {
        // 这里正是三份实现口径打架的地方: 旧 Reader 会用 checked((uint)...) 抛 OverflowException。
        var data = Cat(Box("ftyp", 0), LargeBox("mdat", (long)uint.MaxValue + 10, 0));

        var boxes = Mp4Io.EnumerateBoxes(data, 0, data.Length);

        Assert.Single(boxes);
        Assert.Equal("ftyp", boxes[0].Type);
    }

    [Fact]
    public void size为零表示一直到结束()
    {
        var tail = Cat(Box("moov", 8), new byte[] { 1, 2, 3, 4 });
        BinaryPrimitives.WriteUInt32BigEndian(tail.AsSpan(0), 0);     // moov 头部声明 size == 0
        var data = Cat(Box("ftyp", 0), tail);

        var boxes = Mp4Io.EnumerateBoxes(data, 0, data.Length);

        var last = Assert.Single(boxes.Skip(1));
        Assert.Equal("moov", last.Type);
        Assert.Equal(data.Length - 8, last.Size);
    }

    [Fact]
    public void 越界的长度当场停止()
    {
        // 声明 100 字节但只有 16 字节可用
        var data = Cat(Box("ftyp", 0));
        var bad = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(bad, 100);
        System.Text.Encoding.ASCII.GetBytes("moov").CopyTo(bad, 4);
        data = Cat(data, bad);

        var boxes = Mp4Io.EnumerateBoxes(data, 0, data.Length);

        Assert.Single(boxes);
        Assert.Equal("ftyp", boxes[0].Type);
    }

    [Fact]
    public void 长度小于头长时不进入死循环()
    {
        var bad = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(bad, 4);               // 4 < 8
        System.Text.Encoding.ASCII.GetBytes("junk").CopyTo(bad, 4);

        var boxes = Mp4Io.EnumerateBoxes(bad, 0, bad.Length);

        Assert.Empty(boxes);
    }

    [Fact]
    public void 尾巴不足8字节被忽略()
    {
        var data = Cat(Box("ftyp", 0), new byte[] { 0, 0, 1, 2, 3 });

        var boxes = Mp4Io.EnumerateBoxes(data, 0, data.Length);

        Assert.Single(boxes);
    }

    [Fact]
    public void end超出数组长度时夹取而不抛()
    {
        var data = Cat(Box("ftyp", 0), Box("moov", 0));

        var boxes = Mp4Io.EnumerateBoxes(data, 0, data.Length + 4096);

        Assert.Equal(2, boxes.Count);
    }

    [Fact]
    public void 子范围从start开始枚举且偏移是数组下标()
    {
        var inner = Cat(Box("stts", 8), Box("stsz", 8));
        var data = Cat(Box("ftyp", 0), Container("moov", inner));

        // moov 的 payload 起始 = 8(ftyp 整个) + 8(moov 头)
        var boxes = Mp4Io.EnumerateBoxes(data, 16, 16 + inner.Length);

        Assert.Equal(new[] { "stts", "stsz" }, boxes.Select(b => b.Type).ToArray());
        Assert.Equal(16, boxes[0].Offset);          // ★ 偏移是整段数组的下标, 不是相对子范围的
        Assert.Equal(16 + 16, boxes[1].Offset);
    }

    [Fact]
    public void 空输入返回空表()
    {
        Assert.Empty(Mp4Io.EnumerateBoxes(Array.Empty<byte>(), 0, 0));
        Assert.Empty(Mp4Io.EnumerateBoxes(new byte[3], 0, 3));
    }
}

/// <summary>
/// <see cref="Mp4Io.EnumerateTopLevelBoxes(string)"/> 的回归测试（文件层，偏移用 long）。
///
/// ★ 这一层原来也是三份实现（`DashRemuxer.TopLevelBoxes`、`Mp4ChapterReader.ReadTopLevel`、
///   `Mp4ChapterWriter.ReadTopLevel`）。后两份用 `checked((long)ReadU64(...))`，头部声明
///   超过 `long.MaxValue` 时直接抛 `OverflowException`；而章节读写的调用方处理的是
///   **用户磁盘上的任意 mp4**。用例 3 就是钉这条。
/// ★ 它和字节数组那层**不能合并成一份**：下载产物可能超过 2GB，这里必须用 long，
///   而 <see cref="Mp4Box"/> 是 int。口径（遇到不一致就停、不抛）是一致的，类型不同是有意的。
/// </summary>
public class Mp4IoFileBoxTests
{
    private static string WriteTemp(byte[] content)
    {
        var path = Path.Combine(Path.GetTempPath(), "bd-mp4box-" + Guid.NewGuid().ToString("N")[..8] + ".mp4");
        File.WriteAllBytes(path, content);
        return path;
    }

    private static byte[] Box(string type, int payloadLength)
    {
        var buf = new byte[8 + payloadLength];
        BinaryPrimitives.WriteUInt32BigEndian(buf, (uint)buf.Length);
        System.Text.Encoding.ASCII.GetBytes(type).CopyTo(buf, 4);
        return buf;
    }

    private static byte[] LargeBox(string type, long declaredSize, int payloadLength)
    {
        var buf = new byte[16 + payloadLength];
        BinaryPrimitives.WriteUInt32BigEndian(buf, 1);
        System.Text.Encoding.ASCII.GetBytes(type).CopyTo(buf, 4);
        BinaryPrimitives.WriteUInt64BigEndian(buf.AsSpan(8), (ulong)declaredSize);
        return buf;
    }

    private static byte[] Cat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    private static List<Mp4FileBox> Read(byte[] content)
    {
        var path = WriteTemp(content);
        try { return Mp4Io.EnumerateTopLevelBoxes(path); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void 顶层盒子按顺序与偏移()
    {
        var data = Cat(Box("ftyp", 8), Box("moov", 16), Box("mdat", 4));

        var boxes = Read(data);

        Assert.Equal(new[] { "ftyp", "moov", "mdat" }, boxes.Select(b => b.Type).ToArray());
        Assert.Equal(0L, boxes[0].Offset);
        Assert.Equal(16L, boxes[0].Size);
        Assert.Equal(16L, boxes[1].Offset);
        Assert.Equal(40L, boxes[2].Offset);
        Assert.All(boxes, b => Assert.Equal(8, b.Header));
    }

    [Fact]
    public void largesize头报告16()
    {
        var data = Cat(Box("ftyp", 0), LargeBox("mdat", 24, 8));

        var boxes = Read(data);

        Assert.Equal(2, boxes.Count);
        Assert.Equal(16, boxes[1].Header);
        Assert.Equal(24L, boxes[1].Size);
        Assert.Equal(8L, boxes[1].Offset);
    }

    [Fact]
    public void largesize声明超过longMax时停止不抛()
    {
        // 旧实现这里是 checked((long)ReadU64(...)) => OverflowException
        var data = Cat(Box("ftyp", 0), LargeBox("mdat", long.MaxValue, 0));
        // 把声明改成 ulong.MaxValue（比 long.MaxValue 还大）
        BinaryPrimitives.WriteUInt64BigEndian(data.AsSpan(16), ulong.MaxValue);

        var boxes = Read(data);

        Assert.Single(boxes);
        Assert.Equal("ftyp", boxes[0].Type);
    }

    [Fact]
    public void size为零表示一直到文件尾()
    {
        var tail = Cat(Box("moov", 8), new byte[] { 1, 2, 3, 4 });
        BinaryPrimitives.WriteUInt32BigEndian(tail.AsSpan(0), 0);
        var data = Cat(Box("ftyp", 0), tail);

        var boxes = Read(data);

        Assert.Equal(2, boxes.Count);
        Assert.Equal("moov", boxes[1].Type);
        Assert.Equal(data.Length - 8, boxes[1].Size);
    }

    [Fact]
    public void 声明长度远超文件时停止()
    {
        // 声明 3GB（超过 int.MaxValue）：用 long 相加才不会溢出成负数
        var data = Cat(Box("ftyp", 0), LargeBox("mdat", 3L * 1024 * 1024 * 1024, 0));

        var boxes = Read(data);

        Assert.Single(boxes);
    }

    [Fact]
    public void 空文件与不足8字节返回空表()
    {
        Assert.Empty(Read(Array.Empty<byte>()));
        Assert.Empty(Read(new byte[5]));
    }
}
