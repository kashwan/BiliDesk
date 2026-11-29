using System;
using System.IO;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>播放器诊断日志(feat/mpv-core): 时间戳格式是排障时的关键, 锁住它。</summary>
public class PlayerLogTests
{
    [Fact]
    public void 每行加时间戳且保留空行()
    {
        var now = new DateTime(2026, 11, 22, 10, 0, 0, 123);
        var text = PlayerLog.WithTimestamps("a\n\nb\n", now);
        Assert.Equal("[10:00:00.123] a\n\n[10:00:00.123] b\n", text);
    }

    [Fact]
    public void CRLF输入不会把回车带进日志()
    {
        var now = new DateTime(2026, 11, 22, 10, 0, 0, 0);
        var text = PlayerLog.WithTimestamps("a\r\nb", now);
        Assert.Equal("[10:00:00.000] a\n[10:00:00.000] b", text);
    }

    [Fact]
    public void 空内容不产生行()
    {
        Assert.Equal("", PlayerLog.WithTimestamps("", DateTime.Now));
    }

    [Fact]
    public void Flush_清空缓冲后可重复调用()
    {
        PlayerLog.Flush();
        PlayerLog.Write("flush-test\n");
        PlayerLog.Flush();
        PlayerLog.Flush();
    }

    [Fact]
    public void TryFlush_超时到点也不抛异常()
    {
        // 崩溃路径专用: 拿不到锁/写盘失败都必须静默返回, 绝不能把进程挂在异常上。
        PlayerLog.Write("try-flush-test\n");
        PlayerLog.TryFlush(0);
        PlayerLog.TryFlush(1_000);
    }

    [Fact]
    public void FilePath_始终跟随当前数据目录()
    {
        // 必须是计算属性而不是类型初始化时固化的字段:
        // AppPaths.Init() 之前读到的空 DataDir 不能把路径永久固化。
        Assert.Equal(Path.Combine(AppPaths.DataDir, "player-debug.txt"), PlayerLog.FilePath);
    }
}
