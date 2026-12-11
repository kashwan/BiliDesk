using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using BiliDesk.Helpers;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// <see cref="DashRemuxer.TryMerge"/> 的回归测试。
///
/// ★ 为什么要这一组: 这是仓库里**唯一**产出二进制文件的路径
///   （`VideoDownloader` 与 `ShortVideoCache` 都依赖它），而此前只有
///   `DashRemuxerSizeTests` 覆盖 stco/co64 的两个尺寸判据 ——
///   合流本体（moov/stbl 组装、样本表翻译、越界拒绝）一条用例都没有。
///
/// ★ 夹具是 ffmpeg 生成的**真实分片 MP4**（`BiliDesk.Tests/fixtures/`，共 21KB），
///   刻意做成两份**不同的 tfhd 基准形状**，因为这两者在 ISO 里含义不同、算错会静默产出坏文件：
///   <code>
///   ffmpeg -f lavfi -i testsrc=size=160x120:rate=10:duration=1 -c:v libx264 -g 10 \
///          -pix_fmt yuv420p -f mp4 -movflags frag_keyframe+empty_moov+default_base_moof v-moof.m4s
///   ffmpeg -f lavfi -i testsrc=size=160x120:rate=10:duration=1 -c:v libx264 -g 10 \
///          -pix_fmt yuv420p -f mp4 -movflags frag_keyframe+empty_moov            v-base.m4s
///   ffmpeg -f lavfi -i sine=frequency=440:duration=1 -c:a aac -ar 44100 -ac 1 \
///          -f mp4 -movflags frag_keyframe+empty_moov+default_base_moof            a.m4s
///   </code>
///   `v-moof.m4s` 走 default-base-is-moof（B 站片源的形状），`v-base.m4s` 显式写
///   tfhd.base_data_offset（部分 muxer 的形状）。
///
/// ★ 断言用的 box 读取器是测试侧自己写的（<see cref="BoxProbe"/>），不复用产品代码 ——
///   否则就是"用被测实现验证被测实现"，算错偏移时两边一起错、测试照样绿。
/// </summary>
public class DashRemuxerMergeTests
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

    /// <summary>在独立临时目录里合流, 用完清掉。</summary>
    private static (bool Ok, string? Error, string OutPath, string Dir) Merge(string video, string audio)
    {
        var dir = Path.Combine(Path.GetTempPath(), "bd-remux-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var outPath = Path.Combine(dir, "out.mp4");
        var ok = DashRemuxer.TryMerge(Fixture(video), Fixture(audio), outPath, out var error);
        return (ok, error, outPath, dir);
    }

    [Theory]
    [InlineData("v-moof.m4s")]   // default-base-is-moof(B 站片源形状)
    [InlineData("v-base.m4s")]   // tfhd 显式 base_data_offset
    public void 合流产出普通MP4而不是分片MP4(string video)
    {
        var (ok, error, outPath, dir) = Merge(video, "a.m4s");
        try
        {
            Assert.True(ok, "合流失败: " + error);

            var data = File.ReadAllBytes(outPath);
            var top = BoxProbe.TopLevel(data);

            Assert.Equal("ftyp", top[0].Type);                    // ftyp 必须打头
            Assert.Contains(top, b => b.Type == "moov");
            Assert.Contains(top, b => b.Type == "mdat");
            // ★ 产物必须是普通 MP4: 分片形态(moof)在真机上跳转花屏 + 音轨不同步, 见类注释
            Assert.DoesNotContain(top, b => b.Type == "moof");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("v-moof.m4s")]
    [InlineData("v-base.m4s")]
    public void 两条轨的样本数与源分片一致(string video)
    {
        var videoSrc = File.ReadAllBytes(Fixture(video));
        var audioSrc = File.ReadAllBytes(Fixture("a.m4s"));

        var (ok, error, outPath, dir) = Merge(video, "a.m4s");
        try
        {
            Assert.True(ok, "合流失败: " + error);
            var data = File.ReadAllBytes(outPath);
            var counts = BoxProbe.EveryTrackSampleCount(data);

            // 样本表翻译错(tfhd/trun 缺省链、base_data_offset、chunk 切分)的表现就是这里的数字不对。
            Assert.Equal(2, counts.Count);
            Assert.Equal(BoxProbe.SumTrunSampleCount(videoSrc), counts[0]);
            Assert.Equal(BoxProbe.SumTrunSampleCount(audioSrc), counts[1]);
            // 夹具固定为 1 秒 @10fps + 45 个 AAC 帧 —— 顺手钉住"没丢样本"。
            Assert.Equal(10, counts[0]);
            Assert.Equal(45, counts[1]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void 截断的源文件返回失败并给出原因()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bd-remux-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            // 砍掉后 2/3: moof 头还在, mdat 已经没了
            var src = File.ReadAllBytes(Fixture("v-moof.m4s"));
            var bad = Path.Combine(dir, "trunc.m4s");
            File.WriteAllBytes(bad, src.Take(src.Length / 3).ToArray());

            var ok = DashRemuxer.TryMerge(bad, Fixture("a.m4s"), Path.Combine(dir, "o.mp4"), out var error);

            Assert.False(ok);
            Assert.False(string.IsNullOrWhiteSpace(error));
            Assert.False(File.Exists(Path.Combine(dir, "o.mp4")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void moof后面不是mdat时拒绝合流()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bd-remux-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            // 把 mdat 的盒子类型改成 free: moof 后面就不再是 mdat 了
            var src = File.ReadAllBytes(Fixture("v-moof.m4s"));
            var mdat = BoxProbe.TopLevel(src).First(b => b.Type == "mdat");
            Encoding.ASCII.GetBytes("free").CopyTo(src, mdat.Offset + 4);
            var bad = Path.Combine(dir, "nomdat.m4s");
            File.WriteAllBytes(bad, src);

            var ok = DashRemuxer.TryMerge(bad, Fixture("a.m4s"), Path.Combine(dir, "o.mp4"), out var error);

            Assert.False(ok);
            Assert.Contains("mdat", error);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void 视频与音频的轨道号不冲突()
    {
        // 源分片里两路都自称 track 1; 合流时必须重编号成 1/2, 否则 ogg/mp4 解复用器只认一条。
        var (ok, error, outPath, dir) = Merge("v-moof.m4s", "a.m4s");
        try
        {
            Assert.True(ok, "合流失败: " + error);
            var ids = BoxProbe.TrackIds(File.ReadAllBytes(outPath));
            Assert.Equal(2, ids.Count);
            Assert.NotEqual(ids[0], ids[1]);
            Assert.All(ids, id => Assert.True(id > 0));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

/// <summary>
/// 测试侧的最小 MP4 box 读取器。刻意与 <c>DashRemuxer</c> / <c>Mp4ChapterReader</c> 零共享 ——
/// 用它去验证产品实现的样本表翻译, 才不是循环论证。
/// </summary>
internal static class BoxProbe
{
    public readonly record struct Box(string Type, int Offset, int Size);

    public static List<Box> TopLevel(byte[] d)
    {
        var result = new List<Box>();
        var i = 0;
        while (i + 8 <= d.Length)
        {
            var size = (int)U32(d, i);
            var type = Encoding.ASCII.GetString(d, i + 4, 4);
            if (size < 8 || i + size > d.Length) break;
            result.Add(new Box(type, i, size));
            i += size;
        }
        return result;
    }

    /// <summary>按 "a/b/c" 下钻找盒子（只处理 8 字节头: 夹具与产物都不含 largesize）。</summary>
    public static Box? Find(byte[] d, int start, int end, params string[] path)
    {
        Box? hit = null;
        for (var level = 0; level < path.Length; level++)
        {
            hit = null;
            var i = start;
            while (i + 8 <= end)
            {
                var size = (int)U32(d, i);
                var type = Encoding.ASCII.GetString(d, i + 4, 4);
                if (size < 8 || i + size > end) break;
                if (type == path[level]) { hit = new Box(type, i, size); break; }
                i += size;
            }
            if (hit == null) return null;
            start = hit.Value.Offset + 8;
            end = hit.Value.Offset + hit.Value.Size;
        }
        return hit;
    }

    /// <summary>moov 下每条 trak 的 tkhd.track_id（按出现顺序）。</summary>
    public static List<uint> TrackIds(byte[] d)
    {
        var moov = TopLevel(d).FirstOrDefault(b => b.Type == "moov");
        Assert.True(moov.Size > 0, "产物里没有 moov");
        var ids = new List<uint>();
        var i = moov.Offset + 8;
        while (i + 8 <= moov.Offset + moov.Size)
        {
            var size = (int)U32(d, i);
            var type = Encoding.ASCII.GetString(d, i + 4, 4);
            if (size < 8) break;
            if (type == "trak")
            {
                var tkhd = Find(d, i + 8, i + size, "tkhd");
                if (tkhd != null)
                {
                    // tkhd 是 fullbox: 8 头 + 4 ver/flags; v0 的 track_ID 在 +20(creation/modification 各 4),
                    // v1 的两个时间戳是 8 字节 ⇒ +28。
                    var ver = d[tkhd.Value.Offset + 8];
                    ids.Add(U32(d, tkhd.Value.Offset + (ver == 1 ? 28 : 20)));
                }
            }
            i += size;
        }
        return ids;
    }

    /// <summary>每条 trak 的 stsz.sample_count（按出现顺序）。</summary>
    public static List<int> EveryTrackSampleCount(byte[] d)
    {
        var moov = TopLevel(d).FirstOrDefault(b => b.Type == "moov");
        Assert.True(moov.Size > 0, "产物里没有 moov");
        var counts = new List<int>();
        var i = moov.Offset + 8;
        while (i + 8 <= moov.Offset + moov.Size)
        {
            var size = (int)U32(d, i);
            var type = Encoding.ASCII.GetString(d, i + 4, 4);
            if (size < 8) break;
            if (type == "trak")
            {
                var stbl = Find(d, i + 8, i + size, "mdia", "minf", "stbl");
                Assert.True(stbl != null, "trak 里没有 mdia/minf/stbl");
                var stsz = Find(d, stbl.Value.Offset + 8, stbl.Value.Offset + stbl.Value.Size, "stsz");
                Assert.True(stsz != null, "stbl 里没有 stsz");
                // fullbox(4) + sample_size(4) 之后才是 sample_count
                counts.Add((int)U32(d, stsz.Value.Offset + 8 + 8));
            }
            i += size;
        }
        return counts;
    }

    /// <summary>源文件里所有 trun 的 sample_count 之和。</summary>
    public static int SumTrunSampleCount(byte[] d)
    {
        var sum = 0;
        foreach (var moof in TopLevel(d).Where(b => b.Type == "moof"))
        {
            var i = moof.Offset + 8;
            while (i + 8 <= moof.Offset + moof.Size)
            {
                var size = (int)U32(d, i);
                var type = Encoding.ASCII.GetString(d, i + 4, 4);
                if (size < 8) break;
                if (type == "traf")
                {
                    var j = i + 8;
                    while (j + 8 <= i + size)
                    {
                        var size2 = (int)U32(d, j);
                        var type2 = Encoding.ASCII.GetString(d, j + 4, 4);
                        if (size2 < 8) break;
                        // trun 是 fullbox: 8 头 + 4 ver/flags 之后才是 sample_count
                        if (type2 == "trun") sum += (int)U32(d, j + 12);
                        j += size2;
                    }
                }
                i += size;
            }
        }
        return sum;
    }

    private static uint U32(byte[] d, int i) =>
        (uint)(d[i] << 24 | d[i + 1] << 16 | d[i + 2] << 8 | d[i + 3]);
}
