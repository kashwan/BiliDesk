using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// <see cref="DanmakuParser.ParseSegReply"/> 的回归测试。
///
/// ★ 为什么需要: 这是全应用**唯一**去解析"不可信二进制"(服务端 protobuf 段)的入口,
///   而它外面只有一层空 catch —— 解析中断时返回已成功的那部分, 不抛给上层。
///   这个设计是对的, 代价是**解析错误的表现是"弹幕安静地少一段"**, 没有任何报错。
///   所以越界判定必须钉死, 尤其是"长度字段大到让 `_pos + len` 在 int 里溢出"这条 ——
///   溢出成负数会绕过越界检查, 再由 Slice 抛出去、被那层 catch 吞掉。
///
/// 夹具全部在代码里拼 protobuf 字节, 不依赖二进制文件。
/// </summary>
public class DanmakuParserTests
{
    // ---- protobuf 小工具 ----

    private static byte[] Varint(ulong v)
    {
        var buf = new List<byte>();
        while (v >= 0x80)
        {
            buf.Add((byte)(v | 0x80));
            v >>= 7;
        }
        buf.Add((byte)v);
        return buf.ToArray();
    }

    private static byte[] Tag(int field, int wire) => Varint((ulong)((field << 3) | wire));

    private static byte[] VarintField(int field, ulong value) =>
        Tag(field, 0).Concat(Varint(value)).ToArray();

    private static byte[] LenField(int field, byte[] payload) =>
        Tag(field, 2).Concat(Varint((ulong)payload.Length)).Concat(payload).ToArray();

    /// <summary>一条最简 elem: progress(ms) + content。</summary>
    private static byte[] Elem(int progressMs, string content) =>
        VarintField(2, (ulong)progressMs)
            .Concat(LenField(7, System.Text.Encoding.UTF8.GetBytes(content)))
            .ToArray();

    /// <summary>DmSegMobileReply: repeated DanmakuElem elems = 1</summary>
    private static byte[] Reply(params byte[][] elems) =>
        elems.Select(e => LenField(1, e)).SelectMany(b => b).ToArray();

    [Fact]
    public void 正常回复按字段解析()
    {
        var list = DanmakuParser.ParseSegReply(Reply(Elem(5000, "hi!")));

        var one = Assert.Single(list);
        Assert.Equal(5.0, one.Time, precision: 3);   // Time 是秒
        Assert.Equal("hi!", one.Text);
        Assert.Equal(1, one.Mode);                   // 缺省按滚动
        Assert.Equal(0xFFFFFFu, one.Color);          // 缺省白色
    }

    [Fact]
    public void 多条与maxCount上限()
    {
        var data = Reply(Elem(1000, "a"), Elem(2000, "b"), Elem(3000, "c"));

        Assert.Equal(3, DanmakuParser.ParseSegReply(data).Count);
        Assert.Single(DanmakuParser.ParseSegReply(data, maxCount: 1));
        Assert.Equal(2, DanmakuParser.ParseSegReply(data, maxCount: 2).Count);
    }

    [Fact]
    public void 空输入返回空表不抛()
    {
        Assert.Empty(DanmakuParser.ParseSegReply(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void 长度字段巨大时不抛异常只丢弃()
    {
        // 外层 elems 的长度声明成 2^31-1: 直接把它当 int 用会溢出成负数,
        // 溢出的那一版会绕过越界检查再被 Slice 抛出去(最终仍然被 catch 吞掉,
        // 行为看起来一样, 但掩盖了"这里本该拒绝"的事实)。
        var huge = Tag(1, 2).Concat(Varint(int.MaxValue)).ToArray();

        var list = DanmakuParser.ParseSegReply(huge);

        Assert.Empty(list);
    }

    [Fact]
    public void 截断在元素中间时返回已解析部分()
    {
        var full = Reply(Elem(1000, "ok"), Elem(2000, "gone"));
        // 砍掉最后一个字节: 第二条 elem 的长度声明超出现有数据
        var cut = full.Take(full.Length - 1).ToArray();

        var list = DanmakuParser.ParseSegReply(cut);

        // 第一条完好, 第二条被丢弃 —— 关键是**不抛**
        Assert.Single(list);
        Assert.Equal("ok", list[0].Text);
    }

    [Fact]
    public void 未知字段与错误线格式被跳过而不是中断()
    {
        // 一条未知的 varint 字段(field 15)夹在两条有效弹幕之间
        var data = LenField(1, Elem(1000, "a"))
            .Concat(VarintField(15, 42))
            .Concat(LenField(1, Elem(2000, "b")))
            .ToArray();

        var list = DanmakuParser.ParseSegReply(data);

        Assert.Equal(new[] { "a", "b" }, list.Select(x => x.Text).ToArray());
    }

    [Fact]
    public void 不支持的线格式不把整个回复丢掉()
    {
        // 线格式 7 不存在: Skip 会抛, 由外层 catch 兜住 ⇒ 返回此前已解析的部分。
        var data = LenField(1, Elem(1000, "a"))
            .Concat(Tag(3, 7))
            .Concat(LenField(1, Elem(2000, "b")))
            .ToArray();

        var list = DanmakuParser.ParseSegReply(data);

        Assert.Single(list);
        Assert.Equal("a", list[0].Text);
    }

    [Fact]
    public void 内容为空的元素被跳过()
    {
        var list = DanmakuParser.ParseSegReply(Reply(VarintField(2, 1000)));

        Assert.Empty(list);
    }
}
