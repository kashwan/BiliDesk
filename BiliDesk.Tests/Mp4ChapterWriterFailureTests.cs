using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BiliDesk.Helpers;
using BiliDesk.Models;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// <see cref="Mp4ChapterWriter.TryAdd"/> 的**失败分支**回归测试。
///
/// ★ 已有的 <c>Mp4ChapterWriterTests</c> 九条用例全是"写进去 → 读回来"的往返,
///   一条失败断言都没有。而这个方法的契约是"失败只返回 false + error, **不破坏原文件**" ——
///   恰恰是失败路径在决定"下载好的视频会不会被写坏", 却没有用例盯着。
/// </summary>
public class Mp4ChapterWriterFailureTests
{
    private static string RepoRoot { get; } = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "BiliDesk.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("找不到 BiliDesk.sln, 无法定位仓库根");
    }

    private static string Fixture(string name) =>
        Path.Combine(RepoRoot, "BiliDesk.Tests", "fixtures", name);

    private static List<VideoChapter> Chapters() => new()
    {
        new VideoChapter { Content = "开场", FromMs = 0 },
        new VideoChapter { Content = "正片", FromMs = 30_000 },
    };

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bd-chpl-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void 文件不存在时返回失败而不是抛异常()
    {
        var dir = NewDir();
        try
        {
            var ok = Mp4ChapterWriter.TryAdd(Path.Combine(dir, "nope.mp4"), Chapters(), out var error);
            Assert.False(ok);
            Assert.False(string.IsNullOrWhiteSpace(error));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void 非MP4内容返回缺少moov且原文件一字节不改()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "junk.mp4");
            var junk = Enumerable.Range(0, 4096).Select(i => (byte)(i * 31)).ToArray();
            File.WriteAllBytes(path, junk);
            var before = File.ReadAllBytes(path);

            var ok = Mp4ChapterWriter.TryAdd(path, Chapters(), out var error);

            Assert.False(ok);
            Assert.Contains("moov", error);
            Assert.Equal(before, File.ReadAllBytes(path));           // 原文件必须完好
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));          // 临时文件必须清掉
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void 空章节列表返回失败且不碰文件()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "a.mp4");
            File.WriteAllBytes(path, File.ReadAllBytes(Fixture("v-moof.m4s")));
            var before = File.ReadAllBytes(path);

            var ok = Mp4ChapterWriter.TryAdd(path, Array.Empty<VideoChapter>(), out var error);

            Assert.False(ok);
            Assert.False(string.IsNullOrWhiteSpace(error));
            Assert.Equal(before, File.ReadAllBytes(path));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void 合流产物上写章节成功且仍是合法MP4()
    {
        var dir = NewDir();
        try
        {
            // 用 DashRemuxer 产出的普通 MP4 当输入(它的结构与真实下载一致: ftyp+moov+mdat)
            var mp4 = Path.Combine(dir, "video.mp4");
            Assert.True(DashRemuxer.TryMerge(Fixture("v-moof.m4s"), Fixture("a.m4s"), mp4, out var mergeErr),
                "合流失败: " + mergeErr);

            var ok = Mp4ChapterWriter.TryAdd(mp4, Chapters(), out var error);

            Assert.True(ok, "写章节失败: " + error);
            var data = File.ReadAllBytes(mp4);
            Assert.Equal("ftyp", System.Text.Encoding.ASCII.GetString(data, 4, 4));
            // 章节盒子必须真的落进 moov/udta/chpl
            Assert.Contains("chpl", System.Text.Encoding.ASCII.GetString(data, 0, Math.Min(data.Length, 65536)));
            // 原文件不能只剩半个: 顶层盒子必须还能走完
            Assert.True(BoxProbe.TopLevel(data).Count >= 3);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
