using System;
using System.Collections.Generic;
using System.Globalization;

namespace BiliDesk.Mpv;

/// <summary>一次点播/直播请求(纯数据, 便于单测)。</summary>
public sealed record MpvMediaRequest
{
    public required string Url { get; init; }

    /// <summary>DASH 的音轨地址(可选)。由 MpvPlayer 在 FILE_LOADED 后发 `audio-add` 挂上。</summary>
    public string? AudioUrl { get; init; }

    public bool IsLive { get; init; }

    /// <summary>平滑播放: VOD 用 display-resample, 直播退回 audio。</summary>
    public bool SmoothMotion { get; init; }

    /// <summary>B 站 CDN 校验的 Referer; 直播用直播间地址。</summary>
    public string Referer { get; init; } = "https://www.bilibili.com/";

    public string UserAgent { get; init; } = "";

    /// <summary>前向缓存秒数(mpv `cache-secs`): 用户设置页“缓冲”换算后的值。</summary>
    public double CacheSecs { get; init; } = 1.0;

    /// <summary>解复用器前向缓存上限(MiB)。必须能装下 CacheSecs × 码率, 否则先撞这个上限。</summary>
    public int DemuxerMaxBytesMb { get; init; } = 64;

    /// <summary>解复用器回退缓存上限(MiB)。0 = 直播不保留回退缓存。</summary>
    public int DemuxerMaxBackBytesMb { get; init; } = 64;

    /// <summary>本次加载使用的 hwdec 取值（空 = 不写，沿用引擎初始化时的全局值）。</summary>
    public string Hwdec { get; init; } = "";

    /// <summary>软解时 `vd-lavc-threads` 封顶值；0 = 写回 "0"(恢复自动)。</summary>
    public int VdLavcThreads { get; init; }
}

/// <summary>播放器(进程级)选项。</summary>
public sealed record MpvGlobalOptions
{
    /// <summary>无窗口/无音频输出(探针、离线压测用)。</summary>
    public bool Headless { get; init; }

    /// <summary>嵌入的宿主窗口句柄(0 = 不嵌入, mpv 自己开窗)。</summary>
    public long WindowId { get; init; }

    /// <summary>硬解: auto / no / d3d11va ...</summary>
    public string Hwdec { get; init; } = "auto";

    /// <summary>软解时 `vd-lavc-threads` 封顶用的逻辑核数(默认取 Environment.ProcessorCount, 便于单测覆写)。</summary>
    public int ProcessorCount { get; init; } = Environment.ProcessorCount;

    public bool VerboseLog { get; init; }

    /// <summary>暂停时保持音频流(--audio-stream-silence)。</summary>
    public bool AudioStreamSilence { get; init; }

    /// <summary>平滑播放(video-sync=display-resample + interpolation)。</summary>
    public bool SmoothMotion { get; init; }

    /// <summary>
    /// 输出驱动覆盖(空 = 按 Headless/Hwdec 自动选)。卡片悬停预览走 render API 的
    /// <c>libmpv</c> VO —— 没有原生窗口，画面由 <see cref="MpvRenderContext"/> 软件渲染回读。
    /// </summary>
    public string Vo { get; init; } = "";

    /// <summary>音频输出覆盖(空 = 按 Headless 选)。预览不需要声音，传 null。</summary>
    public string Ao { get; init; } = "";

    /// <summary>在 mpv_initialize 之前额外写入的选项(预览用 <c>aid=no</c> 不选音轨)。</summary>
    public IReadOnlyDictionary<string, string>? ExtraOptions { get; init; }
}

/// <summary>
/// 把 <see cref="MpvMediaRequest"/> 翻译成 libmpv 的选项键值对(纯函数, 单测直接断言)。
///
/// ★ 为什么单独抽出来: 选项名/取值格式是"错了就静默不生效"的东西 —— 拼错一个字母,
///   mpv 只会回一个 error, 播放照常, 直到某天发现"缓冲设置怎么没用"。锁在单测里。
/// </summary>
public static class MpvOptions
{
    /// <summary>进程级选项(mpv_set_option_string, 必须在 mpv_initialize 之前设)。</summary>
    public static List<KeyValuePair<string, string>> BuildGlobal(MpvGlobalOptions o)
    {
        // Vulkan / 原生 NVDEC 走 gpu-next + Vulkan 上下文；其余 d3d11 系显式 d3d11 context。
        // ★ HDR 若将来启用, 必须在这里强制 gpu-next (target-colorspace-hint 只支持 gpu-next),
        //   不能跟着 hwdec 分支漂移 —— 现在不暴露 HDR 档, 所以没有这个开关。
        var useGpuNext = o.Hwdec is "vulkan" or "vulkan-copy" or "nvdec";

        var list = new List<KeyValuePair<string, string>>
        {
            // 不加载用户配置、不开终端/OSC、不抢键盘 —— 这是一个嵌入式的播放内核
            Pair("config", "no"),
            Pair("terminal", "no"),
            Pair("input-default-bindings", "no"),
            Pair("input-vo-keyboard", "no"),
            Pair("osc", "no"),
            // 不做 youtube-dl 回退: 我们只放直链, 失败时它只会拖慢报错并刷日志
            Pair("ytdl", "no"),
            Pair("osd-level", "0"),
            Pair("idle", "yes"),
            Pair("keep-open", "yes"),
            Pair("keep-open-pause", "yes"),
            Pair("audio-client-name", "BiliDesk"),
            Pair("hwdec", o.Hwdec),
            Pair("vo", o.Vo.Length > 0 ? o.Vo : (o.Headless ? "null" : (useGpuNext ? "gpu-next" : "gpu"))),
            Pair("ao", o.Ao.Length > 0 ? o.Ao : (o.Headless ? "null" : "wasapi")),
            // 网络流: 开缓存, 但不要因为缓存停顿而永远停住
            Pair("cache", "yes"),
            Pair("cache-pause", "yes"),
            // ★ 2026-12 实机日志: B 站 CDN 上 HTTP/2 多路复用频繁报
            //   "curlStream error in the HTTP/2 framing layer" / "curlFailure when receiving data"
            //   (一份日志 58 次, 伴随卡顿与 A/V desync)。mpv 内置 libcurl 后端支持强制 HTTP/1.1,
            //   牺牲少量复用收益换稳定连接。
            Pair("curl-http-version", "1.1"),
            Pair("audio-stream-silence", o.AudioStreamSilence ? "yes" : "no"),
            Pair("network-timeout", "15"),
        };

        if (o.Hwdec == "no")
        {
            // 软解给 FFmpeg 帧级解码线程封顶 2~4(硬解不写, 保持 mpv 默认 auto)。
            list.Add(Pair("vd-lavc-threads",
                Playback.SoftwareDecodePolicy.ThreadCount(o.ProcessorCount)
                    .ToString(CultureInfo.InvariantCulture)));
        }

        if (!o.Headless)
        {
            if (o.SmoothMotion)
            {
                // 24fps 在 60Hz 屏上的 3:2 抖动, 靠 display-resample + interpolation 抹平。
                // 直播会在 BuildStreamOptions 里改回 audio(插帧对持续流没有意义, 反而增加延迟)。
                list.Add(Pair("video-sync", "display-resample"));
                list.Add(Pair("interpolation", "yes"));
                list.Add(Pair("tscale", "oversample"));
            }
            if (o.Hwdec is "vulkan" or "vulkan-copy" or "nvdec")
            {
                // Windows 上的 Vulkan 上下文是 winvk; 只写 gpu-api 不写 context 时组合不完整。
                list.Add(Pair("gpu-api", "vulkan"));
                list.Add(Pair("gpu-context", "winvk"));
            }
            else if (o.Hwdec is "d3d11va" or "d3d11va-copy")
            {
                // mpv 文档: d3d11va 要求 --gpu-context=d3d11(或 angle), 不能只靠 auto。
                list.Add(Pair("gpu-context", "d3d11"));
            }
        }
        if (o.WindowId != 0)
            list.Add(Pair("wid", o.WindowId.ToString(CultureInfo.InvariantCulture)));

        if (o.VerboseLog)
            list.Add(Pair("msg-level", "all=v"));

        if (o.ExtraOptions != null)
            foreach (var kv in o.ExtraOptions)
                list.Add(Pair(kv.Key, kv.Value));

        return list;
    }

    /// <summary>
    /// 单个媒体的流选项(全部走**全局**属性: 选项名本身就是属性名, 不带任何前缀, 在 loadfile 之前设)。
    /// ★ 2026-12: 不再写 `file-local-options/*` —— mpv 规定无文件在播/加载时写 file-local 会报错,
    ///   旧代码因此全部静默回退成全局。这里如实按全局设置; 真正需要每文件的 start 由
    ///   loadfile 第 4 参传(见 <see cref="BuildLoadFileCommand"/>)。
    /// </summary>
    public static List<KeyValuePair<string, string>> BuildStreamOptions(MpvMediaRequest r)
    {
        var list = new List<KeyValuePair<string, string>>();

        // 网络头: mpv 的格式是 "Name: value" 逗号分隔。
        // ★★ 值里的逗号必须转义: 浏览器 UA 天生带 "(KHTML, like Gecko)" —— 不转义会被
        //    mpv 的列表解析器切成两条畸形头, CDN 直接回 HTTP 400(实测 estgcos 必现)。
        var headers = new List<string>();
        if (!string.IsNullOrWhiteSpace(r.Referer)) headers.Add("Referer: " + EscapeHeaderValue(r.Referer));
        if (!string.IsNullOrWhiteSpace(r.UserAgent)) headers.Add("User-Agent: " + EscapeHeaderValue(r.UserAgent));
        if (headers.Count > 0)
            list.Add(Pair("http-header-fields", string.Join(",", headers)));

        // 精确 seek + 变速不变调
        list.Add(Pair("hr-seek", "yes"));
        list.Add(Pair("audio-pitch-correction", "yes"));

        // 硬解 / 软解解码线程：每次 load 都写全，避免上一次软解回退的粘性值残留。
        // ★ 初始化后必须走 options/ 属性路径（mpv_set_property_string 才能生效）；
        //   裸写 hwdec 在初始化后不是可写属性。
        if (!string.IsNullOrEmpty(r.Hwdec)) list.Add(Pair("options/hwdec", r.Hwdec));
        list.Add(Pair("options/vd-lavc-threads",
            r.VdLavcThreads > 0 ? r.VdLavcThreads.ToString(CultureInfo.InvariantCulture) : "0"));

        // 视频流被 CDN 掐断时尽快重连(mpv 默认等 3~7 秒, 期间画面冻住、声音还在走)
        list.Add(Pair("stream-lavf-o", "reconnect=1,reconnect_streamed=1,reconnect_delay_max=2"));

        // 平滑播放: VOD 用 display-resample + 插帧, 直播固定 audio(不引入插帧延迟)。
        // 这两个值每次 load 都写一遍, 避免上一条直播/点播的设置残留到下一条。
        var smooth = r.SmoothMotion && !r.IsLive;
        list.Add(Pair("video-sync", smooth ? "display-resample" : "audio"));
        list.Add(Pair("interpolation", smooth ? "yes" : "no"));

        // ★ 2026-12: 长视频单连接被 CDN 限速/回收时, mpv 文档建议把可 seek 流拆成
        //   固定大小的 Range 请求; 实机日志里 50~140MB 偏移处的 curl 重试正是这种长连接。
        //   直播是非 seekable 流, 该选项会被忽略, 不传。
        if (!r.IsLive)
            list.Add(Pair("curl-max-request-size", "32MiB"));

        // ★ 2026-12: 真正决定网络缓冲的是 cache-secs(不是 demuxer-readahead-secs);
        //   mpv 文档明确 cache 开启时 cache-secs 会覆盖 readahead-secs。两个都写,
        //   本地文件/未来 cache 关闭时仍有一致的预读语义。
        list.Add(Pair("cache-secs", r.CacheSecs.ToString("0.###", CultureInfo.InvariantCulture)));
        list.Add(Pair("demuxer-readahead-secs",
            r.CacheSecs.ToString("0.###", CultureInfo.InvariantCulture)));
        list.Add(Pair("demuxer-max-bytes", Bytes(r.DemuxerMaxBytesMb)));
        list.Add(Pair("demuxer-max-back-bytes", Bytes(r.DemuxerMaxBackBytesMb)));

        return list;
    }

    /// <summary>bytesize 选项: 0 必须写成裸 "0", 其余带 MiB 后缀。</summary>
    private static string Bytes(int mb) =>
        mb <= 0 ? "0" : mb.ToString(CultureInfo.InvariantCulture) + "MiB";

    /// <summary>转义 mpv 列表选项里的分隔符(逗号)与反斜杠, 否则 UA 会被切成两条头。</summary>
    public static string EscapeHeaderValue(string value) =>
        value.Replace("\\", "\\\\").Replace(",", "\\,");

    private static KeyValuePair<string, string> Pair(string name, string value) => new(name, value);

    /// <summary>
    /// DASH 外部音轨的加载命令。
    /// ★ 实测: libmpv 运行期写 `audio-file` 不生效(轨道表里没有音轨),
    ///   必须等 FILE_LOADED 之后发 `audio-add` —— 见 MpvPlayer.AttachExternalAudio。
    /// </summary>
    public static string[] BuildAudioAddCommand(string audioUrl) => new[] { "audio-add", audioUrl };

    /// <summary>
    /// 加载命令。
    /// ★ 不加 `start=` 起播参数: 续播目标要先按真实流长夹取/校验, 而那是文件加载后才知道的
    ///   (见 `PlayerWindow` 的 `_resumeAfterSwitchMs` 与 ResumePolicy)。全局 `start` 还会残留到
    ///   下一个视频, 所以一并不用。
    /// ★ 外部音轨不塞进 loadfile options —— 实测带查询串/逗号的 URL 会让
    ///   options 解析器报 "Expected '=' and a value"，整条 loadfile 失败。
    ///   改回 FILE_LOADED 后的 audio-add（见 MpvPlayer.AttachExternalAudio）。
    /// </summary>
    public static string[] BuildLoadFileCommand(string url) => new[] { "loadfile", url, "replace" };

    /// <summary>
    /// 绝对精确 seek 的命令参数。
    /// ★ flags 必须是**单个 token**(absolute+exact): mpv 的 seek 只有 target + flags 两个参数,
    ///   把 "absolute" 和 "exact" 分开传会被判成多余参数, 整条命令返回
    ///   MPV_ERROR_INVALID_PARAMETER 且不执行 —— 这正是 2026-12 修掉的那个坑。
    /// </summary>
    public static string[] BuildSeekCommand(double seconds) =>
        new[] { "seek", seconds.ToString("0.###", CultureInfo.InvariantCulture), "absolute+exact" };
}
