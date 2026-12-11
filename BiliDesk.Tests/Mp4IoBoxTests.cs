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
