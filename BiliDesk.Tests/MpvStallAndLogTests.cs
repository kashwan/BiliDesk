using BiliDesk.Mpv;
using BiliDesk.Playback;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// mpv 实机日志(2026-12-06)里挖出来的两个“静默失效”修复。
/// 共同点: 出问题时**没有任何报错**, 只是某个自愈/清理一直没发生。
/// </summary>
public class MpvStallAndLogTests
{
    // ---------------------------------------------------------------- 解码/失步信号

    [Theory]
    [InlineData("ffmpeg/videohevc: Could not find ref with POC 108")]
    [InlineData("ffmpeg/videohevc: Error constructing the frame RPS.")]
    [InlineData("ffmpeg/videohevc: Skipping invalid undecodable NALU: 1")]
    [InlineData("Error while decoding frame")]
    [InlineData("Invalid NAL unit size")]
    public void 实机HEVC断流的三条报错都算解码失败(string text)
        => Assert.True(DecodeErrorPolicy.IsDecodeError(text));

    [Theory]
    [InlineData("curlStream error in the HTTP/2 framing layer")]
    [InlineData("Audio/Video desynchronisation detected! Possible reasons include")]
    [InlineData("")]
    public void 网络警告不算解码失败(string text)
        => Assert.False(DecodeErrorPolicy.IsDecodeError(text));

    [Fact]
    public void mpv自己的音画失步警告是独立信号()
    {
        const string text = "Audio/Video desynchronisation detected! Possible reasons include too slow";
        Assert.True(DecodeErrorPolicy.IsDesyncWarning(text));
        Assert.True(DecodeErrorPolicy.IsStallSignal(text));
        // 反过来: 解码报错不是失步警告
        Assert.False(DecodeErrorPolicy.IsDesyncWarning("Could not find ref with POC 108"));
    }

    [Fact]
    public void 窗口内累计三条解码错误才触发_且不重复触发()
    {
        var p = new DecodeErrorPolicy();
        const string err = "Could not find ref with POC 1";
        Assert.False(p.Tick(err, 0));
        Assert.False(p.Tick(err, 10));
        Assert.True(p.Tick(err, 20));
        // 冷却期(30s)内即使继续刷也不触发
        Assert.False(p.Tick(err, 30));
        Assert.False(p.Tick(err, 1_000));
        Assert.False(p.Tick(err, 30_000));
        // 冷却过后要重新累计三条
        Assert.False(p.Tick(err, 30_020));
        Assert.False(p.Tick(err, 30_030));
        Assert.True(p.Tick(err, 30_040));
    }

    [Fact]
    public void 音画失步警告立刻触发_不用凑三条()
    {
        var p = new DecodeErrorPolicy();
        Assert.True(p.Tick("Audio/Video desynchronisation detected!", 0));
        // 冷却期内不再触发
        Assert.False(p.Tick("Audio/Video desynchronisation detected!", 1_000));
    }

    [Fact]
    public void 窗口外的零星报错不会累积到触发()
    {
        var p = new DecodeErrorPolicy();
        const string err = "Error constructing the frame RPS.";
        Assert.False(p.Tick(err, 0));
        Assert.False(p.Tick(err, DecodeErrorPolicy.WindowMs + 1));
        Assert.False(p.Tick(err, (DecodeErrorPolicy.WindowMs + 1) * 2));
    }

    [Fact]
    public void 非解码日志不消耗计数()
    {
        var p = new DecodeErrorPolicy();
        Assert.False(p.Tick("curlFailure when receiving data from the peer", 0));
        Assert.False(p.Tick("Could not find ref with POC 1", 10));
        Assert.False(p.Tick("some other warning", 20));
        Assert.False(p.Tick("Could not find ref with POC 1", 30));
        Assert.True(p.Tick("Could not find ref with POC 1", 40));
    }

    [Fact]
    public void 换片后计数归零()
    {
        var p = new DecodeErrorPolicy();
        const string err = "Could not find ref with POC 1";
        Assert.False(p.Tick(err, 0));
        Assert.False(p.Tick(err, 10));
        p.Reset();
        Assert.False(p.Tick(err, 20));
        Assert.False(p.Tick(err, 30));
        Assert.True(p.Tick(err, 40));
    }

    // ---------------------------------------------------------------- 日志折叠

    [Fact]
    public void 首次出现的消息原样输出()
    {
        var d = new MpvLogDeduper();
        Assert.Equal("[mpv] hello", d.Push("[mpv] hello", 0));
    }

    [Fact]
    public void 同一条消息在窗口内被折叠_每二十条补一次汇总()
    {
        var d = new MpvLogDeduper();
        // 第 1 条: 原样输出
        Assert.Equal("[mpv] boom", d.Push("[mpv] boom", 0));
        // 第 2~19 条: 全部折叠
        for (var i = 2; i < MpvLogDeduper.ReportEvery; i++)
            Assert.Null(d.Push("[mpv] boom", 1));
        // 第 20 条: 补一条汇总
        var summary = d.Push("[mpv] boom", 2);
        Assert.NotNull(summary);
        Assert.Contains("重复 20 次", summary);
        Assert.Contains("[mpv] boom", summary);
    }

    [Fact]
    public void 三条消息循环刷屏时各自独立计数()
    {
        // 实机日志就是这个形状: 三条在循环, 从来不相邻。
        var d = new MpvLogDeduper();
        var a = "[mpv] ffmpeg/videohevc: Could not find ref with POC 108";
        var b = "[mpv] ffmpeg/videohevc: Error constructing the frame RPS.";
        var c = "[mpv] ffmpeg/videohevc: Skipping invalid undecodable NALU: 1";
        Assert.Equal(a, d.Push(a, 0));
        Assert.Equal(b, d.Push(b, 0));
        Assert.Equal(c, d.Push(c, 0));
        // 第 2~19 轮全部折叠
        for (var i = 2; i < MpvLogDeduper.ReportEvery; i++)
        {
            Assert.Null(d.Push(a, i));
            Assert.Null(d.Push(b, i));
            Assert.Null(d.Push(c, i));
        }
        // 第 20 轮各补一条汇总
        Assert.Contains("重复 20 次", d.Push(a, 999));
        Assert.Contains("重复 20 次", d.Push(b, 999));
        Assert.Contains("重复 20 次", d.Push(c, 999));
    }

    [Fact]
    public void 超过时间窗重新计数()
    {
        var d = new MpvLogDeduper();
        Assert.Equal("[mpv] x", d.Push("[mpv] x", 0));
        Assert.Null(d.Push("[mpv] x", 1));
        // 隔了很久再来: 这是新的问题, 必须原样输出
        Assert.Equal("[mpv] x", d.Push("[mpv] x", MpvLogDeduper.WindowMs + 1));
    }

    [Fact]
    public void 不同消息互不影响()
    {
        var d = new MpvLogDeduper();
        Assert.Equal("[mpv] a", d.Push("[mpv] a", 0));
        Assert.Equal("[mpv] b", d.Push("[mpv] b", 0));
        Assert.Null(d.Push("[mpv] a", 0));
        Assert.Null(d.Push("[mpv] b", 0));
    }

    [Fact]
    public void Reset之后重新输出()
    {
        var d = new MpvLogDeduper();
        Assert.Equal("[mpv] x", d.Push("[mpv] x", 0));
        Assert.Null(d.Push("[mpv] x", 1));
        d.Reset();
        Assert.Equal("[mpv] x", d.Push("[mpv] x", 2));
    }

    [Fact]
    public void 汇总行不会把超长消息整条贴出来()
    {
        var d = new MpvLogDeduper();
        var longMsg = "[mpv] " + new string('x', 400);
        Assert.Equal(longMsg, d.Push(longMsg, 0));
        for (var i = 2; i < MpvLogDeduper.ReportEvery; i++) d.Push(longMsg, 1);
        var summary = d.Push(longMsg, 2);
        Assert.NotNull(summary);
        Assert.True(summary!.Length < 220);
        Assert.EndsWith("…\n", summary);
    }
}
