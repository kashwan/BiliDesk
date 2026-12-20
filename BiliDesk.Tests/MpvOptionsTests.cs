using System.Linq;
using BiliDesk.Mpv;
using BiliDesk.Models;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// mpv 选项拼装(feat/mpv-core)。选项名/格式错了 mpv 只会静默不生效, 所以逐条锁住。
/// </summary>
public class MpvOptionsTests
{
    [Fact]
    public void seek命令把多个flag合成一个token()
    {
        // mpv 的 seek 是 `seek <target> [<flags>]`; absolute 与 exact 必须用 + 合成一个 token。
        // 分开传会变成 3 个参数, mpv 直接拒绝整条命令(2026-12 修复)。
        Assert.Equal(new[] { "seek", "12.345", "absolute+exact" },
            MpvOptions.BuildSeekCommand(12.345));
    }

    [Fact]
    public void DASH音轨用audio_add命令()
    {
        var args = MpvOptions.BuildAudioAddCommand("https://example.com/audio.m4s");
        Assert.Equal(new[] { "audio-add", "https://example.com/audio.m4s" }, args);
    }

    [Fact]
    public void 头部里的逗号要转义_否则CDN返回400()
    {
        // 浏览器 UA 天生带 "(KHTML, like Gecko)"; 不转义会被 mpv 的逗号列表切成两条畸形头,
        // estgcos 等 CDN 直接回 HTTP 400(2026-11-22 实测)。
        var opts = MpvOptions.BuildStreamOptions(new MpvMediaRequest
        {
            Url = "https://example.com/video.m4s",
            Referer = "https://www.bilibili.com/",
            UserAgent = "Mozilla/5.0 (KHTML, like Gecko) Chrome/131.0.0.0",
        });
        var header = opts.Single(kv => kv.Key == "http-header-fields").Value;
        Assert.Contains("KHTML\\, like Gecko", header);
        Assert.DoesNotContain("KHTML, like Gecko", header);
    }

    [Fact]
    public void 转义同时处理反斜杠()
    {
        Assert.Equal("a\\,b\\\\c", MpvOptions.EscapeHeaderValue("a,b\\c"));
    }

    [Fact]
    public void 流选项里不再写audio_file()
    {
        // 实测 file-local 的 audio-file 不生效, 统一走 audio-add; 这条锁住"别再写回去"
        var opts = MpvOptions.BuildStreamOptions(new MpvMediaRequest
        {
            Url = "https://example.com/video.m4s",
            AudioUrl = "https://example.com/audio.m4s",
        });
        Assert.DoesNotContain(opts, kv => kv.Key == "audio-file");
        // start 不能作为全局属性(会残留到下一个视频), 也不能当 loadfile options 传
        // (见下一条: 续播目标要在文件加载后按真实流长校验)。
        Assert.DoesNotContain(opts, kv => kv.Key == "start");
    }

    [Fact]
    public void loadfile命令不带起播位置()
    {
        // 续播不在 loadfile 里做: 目标要先按真实流长夹取/校验, 而那时文件还没加载。
        // 这条锁住"别再把 start 加回去"——加了就是一条永远不会生效/或落错位置的路径。
        Assert.Equal(new[] { "loadfile", "u", "replace" },
            MpvOptions.BuildLoadFileCommand("u"));
    }

    [Fact]
    public void 请求头按mpv格式拼成逗号分隔()
    {
        var opts = MpvOptions.BuildStreamOptions(new MpvMediaRequest
        {
            Url = "u",
            Referer = "https://www.bilibili.com/",
            UserAgent = "UA/1.0",
        });
        var headers = opts.Single(kv => kv.Key == "http-header-fields").Value;
        Assert.Equal("Referer: https://www.bilibili.com/,User-Agent: UA/1.0", headers);
    }

    [Fact]
    public void 精确seek与变速不变调默认开启()
    {
        var opts = MpvOptions.BuildStreamOptions(new MpvMediaRequest { Url = "u" });
        Assert.Contains(opts, kv => kv.Key == "hr-seek" && kv.Value == "yes");
        Assert.Contains(opts, kv => kv.Key == "audio-pitch-correction" && kv.Value == "yes");
    }

    [Fact]
    public void 全局选项关掉配置与OSC并开硬解()
    {
        var opts = MpvOptions.BuildGlobal(new MpvGlobalOptions());
        Assert.Contains(opts, kv => kv.Key == "config" && kv.Value == "no");
        Assert.Contains(opts, kv => kv.Key == "osc" && kv.Value == "no");
        Assert.Contains(opts, kv => kv.Key == "terminal" && kv.Value == "no");
        Assert.Contains(opts, kv => kv.Key == "hwdec" && kv.Value == "auto");
        Assert.Contains(opts, kv => kv.Key == "idle" && kv.Value == "yes");
        Assert.DoesNotContain(opts, kv => kv.Key == "wid");
    }

    [Fact]
    public void 嵌入时写wid_headless时vo与ao为null()
    {
        var embed = MpvOptions.BuildGlobal(new MpvGlobalOptions { WindowId = 1234 });
        Assert.Contains(embed, kv => kv.Key == "wid" && kv.Value == "1234");

        var headless = MpvOptions.BuildGlobal(new MpvGlobalOptions { Headless = true });
        Assert.Contains(headless, kv => kv.Key == "vo" && kv.Value == "null");
        Assert.Contains(headless, kv => kv.Key == "ao" && kv.Value == "null");
    }

    [Fact]
    public void 缓存参数用cache_secs与前字节表达()
    {
        var opts = MpvOptions.BuildStreamOptions(new MpvMediaRequest
        {
            Url = "u",
            CacheSecs = 3.5,
            DemuxerMaxBytesMb = 64,
            DemuxerMaxBackBytesMb = 32,
        });
        Assert.Contains(opts, kv => kv.Key == "cache-secs" && kv.Value == "3.5");
        Assert.Contains(opts, kv => kv.Key == "demuxer-readahead-secs" && kv.Value == "3.5");
        Assert.Contains(opts, kv => kv.Key == "demuxer-max-bytes" && kv.Value == "64MiB");
        Assert.Contains(opts, kv => kv.Key == "demuxer-max-back-bytes" && kv.Value == "32MiB");
    }

    [Fact]
    public void 直播回退缓存0写成裸数位()
    {
        var opts = MpvOptions.BuildStreamOptions(new MpvMediaRequest
        {
            Url = "u",
            DemuxerMaxBackBytesMb = 0,
        });
        Assert.Contains(opts, kv => kv.Key == "demuxer-max-back-bytes" && kv.Value == "0");
    }

    [Fact]
    public void 软解时给vd_lavc_threads封顶_硬解不写该选项()
    {
        var software = MpvOptions.BuildGlobal(new MpvGlobalOptions { Hwdec = "no", ProcessorCount = 16 });
        Assert.Contains(software, kv => kv.Key == "vd-lavc-threads" && kv.Value == "4");

        var few = MpvOptions.BuildGlobal(new MpvGlobalOptions { Hwdec = "no", ProcessorCount = 4 });
        Assert.Contains(few, kv => kv.Key == "vd-lavc-threads" && kv.Value == "2");

        var hw = MpvOptions.BuildGlobal(new MpvGlobalOptions { Hwdec = "auto", ProcessorCount = 16 });
        Assert.DoesNotContain(hw, kv => kv.Key == "vd-lavc-threads");
    }

    [Fact]
    public void 网络后端强制HTTP11以减少CDN的HTTP2断流()
    {
        // 实机日志：B 站 CDN 上 curlStream/HTTP2 framing 错误频繁，伴随卡顿与 A/V desync。
        var opts = MpvOptions.BuildGlobal(new MpvGlobalOptions());
        Assert.Contains(opts, kv => kv.Key == "curl-http-version" && kv.Value == "1.1");
    }

    [Fact]
    public void 点播把长连接拆成固定Range请求_直播不拆()
    {
        var vod = MpvOptions.BuildStreamOptions(new MpvMediaRequest { Url = "u" });
        Assert.Contains(vod, kv => kv.Key == "curl-max-request-size" && kv.Value == "32MiB");

        var live = MpvOptions.BuildStreamOptions(new MpvMediaRequest { Url = "u", IsLive = true });
        Assert.DoesNotContain(live, kv => kv.Key == "curl-max-request-size");
    }

    [Fact]
    public void 播完停在最后一帧而不是拆掉视频输出()
    {
        var opts = MpvOptions.BuildGlobal(new MpvGlobalOptions());
        Assert.Contains(opts, kv => kv.Key == "keep-open" && kv.Value == "yes");
        Assert.Contains(opts, kv => kv.Key == "keep-open-pause" && kv.Value == "yes");
    }

    [Fact]
    public void 平滑播放开启时全局用display_resample并开插帧()
    {
        var opts = MpvOptions.BuildGlobal(new MpvGlobalOptions { SmoothMotion = true });
        Assert.Contains(opts, kv => kv.Key == "video-sync" && kv.Value == "display-resample");
        Assert.Contains(opts, kv => kv.Key == "interpolation" && kv.Value == "yes");
    }

    [Fact]
    public void 平滑播放关闭时全局不写插帧选项()
    {
        var opts = MpvOptions.BuildGlobal(new MpvGlobalOptions());
        Assert.DoesNotContain(opts, kv => kv.Key == "video-sync");
        Assert.DoesNotContain(opts, kv => kv.Key == "interpolation");
    }

    [Theory]
    [InlineData(false, true, "display-resample", "yes")]
    [InlineData(false, false, "audio", "no")]
    [InlineData(true, true, "audio", "no")]
    [InlineData(true, false, "audio", "no")]
    public void 流选项按直播与平滑播放选择同步方式(bool isLive, bool smooth,
        string sync, string interpolation)
    {
        var opts = MpvOptions.BuildStreamOptions(new MpvMediaRequest
        {
            Url = "u",
            IsLive = isLive,
            SmoothMotion = smooth,
        });
        Assert.Contains(opts, kv => kv.Key == "video-sync" && kv.Value == sync);
        Assert.Contains(opts, kv => kv.Key == "interpolation" && kv.Value == interpolation);
    }

    [Theory]
    [InlineData(HwdecMode.AutoSafe, "auto")]
    [InlineData(HwdecMode.AutoCopy, "auto-copy")]
    [InlineData(HwdecMode.D3D11Va, "d3d11va")]
    [InlineData(HwdecMode.D3D11VaCopy, "d3d11va-copy")]
    [InlineData(HwdecMode.Nvdec, "nvdec")]
    [InlineData(HwdecMode.Vulkan, "vulkan")]
    [InlineData(HwdecMode.No, "no")]
    public void 硬解模式映射到mpv的hwdec(HwdecMode mode, string expected)
    {
        Assert.Equal(expected, mode.ToMpvValue());
    }

    [Fact]
    public void 全局选项带硬件解码与音频流保持开关()
    {
        var opts = MpvOptions.BuildGlobal(new MpvGlobalOptions
        {
            Hwdec = "d3d11va",
            AudioStreamSilence = true,
        });
        Assert.Contains(opts, kv => kv.Key == "hwdec" && kv.Value == "d3d11va");
        Assert.Contains(opts, kv => kv.Key == "audio-stream-silence" && kv.Value == "yes");

        var off = MpvOptions.BuildGlobal(new MpvGlobalOptions());
        Assert.Contains(off, kv => kv.Key == "audio-stream-silence" && kv.Value == "no");
    }

    [Fact]
    public void Vulkan与Nvdec需要gpu_next与winvk上下文()
    {
        var vulkan = MpvOptions.BuildGlobal(new MpvGlobalOptions { Hwdec = "vulkan" });
        Assert.Contains(vulkan, kv => kv.Key == "vo" && kv.Value == "gpu-next");
        Assert.Contains(vulkan, kv => kv.Key == "gpu-api" && kv.Value == "vulkan");
        Assert.Contains(vulkan, kv => kv.Key == "gpu-context" && kv.Value == "winvk");

        var nvdec = MpvOptions.BuildGlobal(new MpvGlobalOptions { Hwdec = "nvdec" });
        Assert.Contains(nvdec, kv => kv.Key == "vo" && kv.Value == "gpu-next");
        Assert.Contains(nvdec, kv => kv.Key == "gpu-api" && kv.Value == "vulkan");
        Assert.Contains(nvdec, kv => kv.Key == "gpu-context" && kv.Value == "winvk");
    }

    [Fact]
    public void D3D11硬解显式使用d3d11上下文()
    {
        // mpv 文档要求 d3d11va 搭配 --gpu-context=d3d11(或 angle), 不能只靠 auto。
        var d3d11 = MpvOptions.BuildGlobal(new MpvGlobalOptions { Hwdec = "d3d11va" });
        Assert.Contains(d3d11, kv => kv.Key == "vo" && kv.Value == "gpu");
        Assert.Contains(d3d11, kv => kv.Key == "gpu-context" && kv.Value == "d3d11");
    }

    [Fact]
    public void 非Windows特定后端不写gpu_context()
    {
        var auto = MpvOptions.BuildGlobal(new MpvGlobalOptions());
        Assert.DoesNotContain(auto, kv => kv.Key == "gpu-context");
        Assert.DoesNotContain(auto, kv => kv.Key == "gpu-api");
    }
}
