using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>应用设置存储(settings.json)</summary>
public partial class SettingsStore
{
    /// <summary>
    /// 播放内核的网络缓冲(毫秒)。
    ///
    /// ★ 起播阶段几乎测不出差别(缓存按网络速度灌, 不按播放速度等); 它真正影响的是
    ///   播放中的抗抖动余量: 值越小越省内存/延迟低, 越大越能扛网络抖动。
    ///   默认 1000, 只开放给愿意用卡顿风险换低延迟的用户。
    /// ★ 只对网络流生效; 改完下一条视频生效, 不需要重建播放内核。
    /// ★ 越界值(手改配置)由 <see cref="SettingsStore"/> 读取时夹回范围内。
    /// </summary>
    public int NetworkCachingMs { get; set; } = 1000;

    /// <summary>网络缓冲可选下限: 再低在丢包链路上会频繁卡顿</summary>
    public const int NetworkCachingMinMs = 300;

    /// <summary>网络缓冲可选上限: 弱网兜底档</summary>
    public const int NetworkCachingMaxMs = 3000;

    /// <summary>网络缓冲的默认值(与 1.3.2 及之前的全局值一致)</summary>
    public const int NetworkCachingDefaultMs = 1000;

    /// <summary>
    /// 缓冲策略(2026-11-01 新增): 自动按带宽/码率挑缓冲值, 还是手动用固定值。
    ///
    /// ★ 默认**自动**: 决策依据见 Services/BufferPolicy.cs —— 实测(探针 bd-probe-startcfix)
    ///   缓冲值对起播几乎无影响, 真正影响的是播放中的抗抖动余量, 而"该留多少余量"
    ///   恰恰取决于网络状况: 固定 1000ms 在快线上浪费内存与延迟, 在慢线上又不够扛抖动。
    ///   最坏情况(测速失败/没测过)自动档回落 1000, 与旧默认一致 —— 风险面极小。
    ///   想要完全旧行为的用户切到"手动"即可(那档恒用 NetworkCachingMs)。
    /// </summary>
    public bool AutoBufferPolicy { get; set; } = true;

    /// <summary>设置缓冲策略并落盘</summary>
    public void SetAutoBufferPolicy(bool auto)
    {
        if (AutoBufferPolicy == auto) return;
        AutoBufferPolicy = auto;
        Save();
    }

    /// <summary>
    /// 硬件解码模式(2026-11-22, mpv 迁移: 原"视频输出模块"改为 --hwdec)。
    ///
    /// ★ 默认 <see cref="Models.HwdecMode.AutoSafe"/>: mpv 优先尝试硬解,
    ///   失败自动回退软解。
    /// ★ 为什么开放切换: 硬解在不同显卡/驱动上表现不一(花屏、绿屏、黑屏、NVIDIA 叠加层);
    ///   出问题时切"关闭"或换一个后端是最快的排查手段。
    /// ★ hwdec 在播放器创建时生效: 改完重新打开播放器即可, 不必重启整个应用。
    /// </summary>
    public HwdecMode HwdecMode { get; set; } = HwdecMode.AutoSafe;

    /// <summary>设置硬件解码模式并落盘(未定义的值回落默认自动模式)</summary>
    public void SetHwdecMode(HwdecMode mode)
    {
        if (!Enum.IsDefined(typeof(HwdecMode), mode)) mode = HwdecMode.AutoSafe;
        if (HwdecMode == mode) return;
        HwdecMode = mode;
        Save();
    }

    /// <summary>
    /// 暂停时保持音频流(对应 mpv `--audio-stream-silence`)。
    /// ★ 默认关: 只有部分声卡/蓝牙耳机在暂停→恢复时爆音、断连的用户才需要开。
    /// </summary>
    public bool AudioStreamSilence { get; set; }

    /// <summary>
    /// 平滑播放(mpv video-sync=display-resample + interpolation, 默认开)。
    /// ★ 主要收益是 24fps 番剧/影视在 60Hz 屏上的 3:2 抖动; 30/60fps 内容基本无感。
    /// ★ 直播自动用 video-sync=audio, 不参与插帧。
    /// ★ 在播放器创建时生效: 改完重新打开播放器窗口即可。
    /// </summary>
    public bool SmoothMotion { get; set; } = true;

    /// <summary>设置平滑播放并落盘</summary>
    public void SetSmoothMotion(bool value)
    {
        if (SmoothMotion == value) return;
        SmoothMotion = value;
        Save();
    }

    /// <summary>
    /// 上次用的搜索类别(见 <see cref="Models.ContentKind"/>: 0=视频 1=直播间 2=番剧 3=UP主)。
    ///
    /// ★ 为什么要记住它(2026-11-12 用户报"番剧依然无法被搜索"):
    ///   从首页搜索框发起搜索时, 搜索页用的是**默认类别(视频)** —— 于是搜"咒术回战"
    ///   出来的是视频, 一条番剧都没有, 用户看到的就是"番剧搜不到"。
    ///   而切到「番剧」tab 后同一关键词立刻能搜到(实测 4 条), 所以真正缺的是
    ///   "记住用户上次停在哪个类别", 让他不必每次手动切。
    /// ★ 与 <see cref="Models.AppSettings.LastSearchKind"/> 是读写契约, 两处必须一致。
    /// </summary>
    public ContentKind SearchKind { get; set; } = ContentKind.Video;

    /// <summary>设置搜索类别并落盘(越界值回落视频)</summary>
    public void SetSearchKind(ContentKind kind)
    {
        if (!Enum.IsDefined(typeof(ContentKind), kind)) kind = ContentKind.Video;
        if (SearchKind == kind) return;
        SearchKind = kind;
        Save();
    }

    /// <summary>
    /// 改"首页推荐用哪套算法"并落盘。
    /// 变了才广播 <see cref="RecommendSourceChanged"/> —— 重复选中同一项不该触发首页重拉。
    /// </summary>
    public void SetRecommendSource(RecommendSource source)
    {
        if (!Enum.IsDefined(typeof(RecommendSource), source)) source = RecommendSource.Web;
        if (RecommendSource == source) return;
        RecommendSource = source;
        Save();
        RecommendSourceChanged?.Invoke();
    }

    /// <summary>
    /// 设置播放器音量并落盘。0~100 之外的值被夹回范围内(老配置可能存着越界值)。
    /// </summary>
    public void SetPlayerVolume(int volume)
    {
        var v = Math.Clamp(volume, 0, 100);
        if (PlayerVolume == v) return;
        PlayerVolume = v;
        Save();
    }

    /// <summary>
    /// 记住长按倍速的档位并落盘(2026-11-28, issue #131)。
    ///
    /// ★ 先过 <see cref="Helpers.FastForwardSpeedPolicy.Normalize"/>: 调用方只应该传三档之一,
    ///   但这里再收一次, 保证落盘的值**永远**是 OSD 能高亮的档位(配置被手改也不会出现
    ///   "三档全暗"或"标着 1.0x 却在 2x 播")。
    /// ★ 长按期间每切一次档就写一次: 写在长按开始/结束那个点都会漏 ——
    ///   结束点可能因为关窗/换片/失焦而走不到(Save 是异步合并写, 频繁调用也只落最后一次)。
    /// </summary>
    public void SetFastForwardRate(float rate)
    {
        var r = Helpers.FastForwardSpeedPolicy.Normalize(rate);
        if (Math.Abs(FastForwardRate - r) < 0.001f) return;
        FastForwardRate = r;
        Save();
    }

    /// <summary>窗口尺寸是否落在可接受的闭区间内(0 表示"尚未记录", 由调用方单独处理)</summary>
    private static bool IsValidPlayerWindowSize(int value, int min, int max)
        => value >= min && value <= max;

    /// <summary>
    /// 窗口坐标是否可用。多屏布局允许负坐标(副屏在主屏左侧/上方), 所以只设绝对值上限,
    /// 不做"必须为正"这类误杀; 两个坐标要么都要, 要么都不要 —— 半新半旧的位置记了等于没记。
    /// </summary>
    private static bool IsValidPlayerWindowPos(int? x, int? y)
        => x.HasValue && y.HasValue
        && Math.Abs(x.Value) <= PlayerWindowPosLimit
        && Math.Abs(y.Value) <= PlayerWindowPosLimit;

    /// <summary>
    /// 改"是否记住播放器窗口大小"并落盘。
    /// 关掉时保留已记录的值(下次再开还能沿用), 只是不再读取/写入 ——
    /// 用户重新打开开关不会突然回到默认尺寸。
    /// </summary>
    public void SetRememberPlayerWindowSize(bool value)
    {
        if (RememberPlayerWindowSize == value) return;
        RememberPlayerWindowSize = value;
        Save();
    }

    /// <summary>
    /// 记录播放器窗口大小**和位置**并落盘(只在"记住窗口大小"开着时生效)。
    /// ★ 调用方传的是 DIP, 这里四舍五入成整数: JSON 里不要出现 1279.999999 这种噪声。
    /// ★ 越界/异常值直接忽略, 不写盘 —— 宁可沿用上一次的好值, 也不要把坏值存进去。
    ///   尺寸有效但坐标异常时仍保存尺寸; 坐标异常**沿用旧坐标**而不是清空:
    ///   典型场景是"窗口按记忆位置打开、用户没拖动就关闭", 此时 WPF 的 Left/Top 可能还是
    ///   NaN 没采到值 —— 那说明位置和上次一模一样, 沿用即可, 清成 null 会让位置记忆丢失。
    /// </summary>
    public void SetPlayerWindowPlacement(double width, double height, double left, double top)
    {
        if (!RememberPlayerWindowSize) return;
        if (!double.IsFinite(width) || !double.IsFinite(height)) return;

        var w = (int)Math.Round(width);
        var h = (int)Math.Round(height);
        if (!IsValidPlayerWindowSize(w, PlayerWindowMinWidth, PlayerWindowMaxWidth)) return;

        // 坐标独立校验: 坏坐标不拖累好尺寸; 无效时沿用旧值(见方法注释), 而不是清成 null。
        int? x = double.IsFinite(left) ? (int)Math.Round(left) : null;
        int? y = double.IsFinite(top) ? (int)Math.Round(top) : null;
        if (!IsValidPlayerWindowPos(x, y)) { x = PlayerWindowLeft; y = PlayerWindowTop; }

        if (PlayerWindowWidth == w && PlayerWindowHeight == h
            && PlayerWindowLeft == x && PlayerWindowTop == y) return;

        PlayerWindowWidth = w;
        PlayerWindowHeight = h;
        PlayerWindowLeft = x;
        PlayerWindowTop = y;
        Save();
    }

    /// <summary>
    /// 记录"关闭时窗口是不是常规最大化", 并落盘(只在"记住窗口大小"开着时生效)。
    ///
    /// ★ 与 <see cref="SetPlayerWindowPlacement"/> 分开一个方法: 最大化状态和几何是两次
    ///   独立判断(用户可能只拖了位置、或在最大化与常规之间切换而不改尺寸), 合并进同一
    ///   签名会让"尺寸没变就整段 return"把状态变化一起吞掉。
    /// ★ 只应由播放器在落盘常规几何的同一时刻调用(两处口径一致, 见 PlayerWindow.PersistNormalPlacement)。
    /// </summary>
    public void SetPlayerWindowMaximized(bool value)
    {
        if (!RememberPlayerWindowSize) return;
        if (PlayerWindowMaximized == value) return;
        PlayerWindowMaximized = value;
        Save();
    }

    /// <summary>
    /// 改"是否记住主界面窗口大小与位置"并落盘(2026-11-20, issue #98)。
    /// 关掉时保留已记录的值(下次再开还能沿用), 只是不再读取/写入。
    /// </summary>
    public void SetRememberMainWindowPlacement(bool value)
    {
        if (RememberMainWindowPlacement == value) return;
        RememberMainWindowPlacement = value;
        Save();
    }

    /// <summary>
    /// 记录主界面窗口大小与位置并落盘(2026-11-20, issue #98)。规则与
    /// <see cref="SetPlayerWindowPlacement"/> 完全一致: DIP 取整、坏尺寸丢弃、
    /// 坏坐标沿用旧值, 不做 0/负数的"清空"。
    /// </summary>
    public void SetMainWindowPlacement(double width, double height, double left, double top)
    {
        if (!RememberMainWindowPlacement) return;
        if (!double.IsFinite(width) || !double.IsFinite(height)) return;

        var w = (int)Math.Round(width);
        var h = (int)Math.Round(height);
        if (!IsValidPlayerWindowSize(w, MainWindowMinWidth, PlayerWindowMaxWidth)) return;
        if (!IsValidPlayerWindowSize(h, MainWindowMinHeight, PlayerWindowMaxHeight)) return;

        int? x = double.IsFinite(left) ? (int)Math.Round(left) : null;
        int? y = double.IsFinite(top) ? (int)Math.Round(top) : null;
        if (!IsValidPlayerWindowPos(x, y)) { x = MainWindowLeft; y = MainWindowTop; }

        if (MainWindowWidth == w && MainWindowHeight == h
            && MainWindowLeft == x && MainWindowTop == y) return;

        MainWindowWidth = w;
        MainWindowHeight = h;
        MainWindowLeft = x;
        MainWindowTop = y;
        Save();
    }

    /// <summary>
    /// 记录图片查看器窗口大小与位置并落盘。规则与
    /// <see cref="SetMainWindowPlacement"/> 完全一致: DIP 取整、坏尺寸丢弃、坏坐标沿用旧值,
    /// 不做 0/负数的"清空"。
    ///
    /// ★ 没有"记住窗口大小"开关: 查看器的诉求就是"别再每次全屏", 加开关只会多一个要解释的概念。
    /// </summary>
    public void SetImageViewerWindowPlacement(double width, double height, double left, double top)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height)) return;

        var w = (int)Math.Round(width);
        var h = (int)Math.Round(height);
        if (!IsValidPlayerWindowSize(w, ImageViewerWindowMinWidth, PlayerWindowMaxWidth)) return;
        if (!IsValidPlayerWindowSize(h, ImageViewerWindowMinHeight, PlayerWindowMaxHeight)) return;

        int? x = double.IsFinite(left) ? (int)Math.Round(left) : null;
        int? y = double.IsFinite(top) ? (int)Math.Round(top) : null;
        if (!IsValidPlayerWindowPos(x, y)) { x = ImageViewerWindowLeft; y = ImageViewerWindowTop; }

        if (ImageViewerWindowWidth == w && ImageViewerWindowHeight == h
            && ImageViewerWindowLeft == x && ImageViewerWindowTop == y) return;

        ImageViewerWindowWidth = w;
        ImageViewerWindowHeight = h;
        ImageViewerWindowLeft = x;
        ImageViewerWindowTop = y;
        Save();
    }

    /// <summary>
    /// 记录"关闭图片查看器时是不是最大化", 并落盘。
    /// ★ 与 <see cref="SetImageViewerWindowPlacement"/> 分开一个方法, 理由同
    ///   <see cref="SetPlayerWindowMaximized"/>: 最大化状态和几何是两次独立判断。
    /// </summary>
    public void SetImageViewerWindowMaximized(bool value)
    {
        if (ImageViewerWindowMaximized == value) return;
        ImageViewerWindowMaximized = value;
        Save();
    }

    /// <summary>
    /// 改「鼠标侧键翻页」总开关并落盘。
    /// ★ 不需要广播: 主窗口在每次鼠标按下时现读该值, 改完立即生效。
    /// </summary>
    public void SetSideKeyNavigationEnabled(bool value)
    {
        if (SideKeyNavigationEnabled == value) return;
        SideKeyNavigationEnabled = value;
        Save();
    }

    /// <summary>改「返回上一页」的鼠标键并落盘(非法 token 回落默认 XButton1)。</summary>
    public void SetSideKeyBackButton(string token)
    {
        var v = SideKeyNavigationPolicy.ToToken(SideKeyNavigationPolicy.ParseBack(token));
        if (SideKeyBackButton == v) return;
        SideKeyBackButton = v;
        Save();
    }

    /// <summary>改「前进下一页」的鼠标键并落盘(非法 token 回落默认 XButton2)。</summary>
    public void SetSideKeyForwardButton(string token)
    {
        var v = SideKeyNavigationPolicy.ToToken(SideKeyNavigationPolicy.ParseForward(token));
        if (SideKeyForwardButton == v) return;
        SideKeyForwardButton = v;
        Save();
    }

    /// <summary>
    /// 设置网络缓冲并落盘。夹回 300~3000 —— 手改配置可能塞进 0 或十万,
    /// 前者等于关掉缓冲(必卡), 后者白占内存。
    /// </summary>
    public void SetNetworkCaching(int ms)
    {
        var v = ms <= 0
            ? NetworkCachingDefaultMs
            : Math.Clamp(ms, NetworkCachingMinMs, NetworkCachingMaxMs);
        if (NetworkCachingMs == v) return;
        NetworkCachingMs = v;
        Save();
    }

    /// <summary>
    /// 是否已同意**当前版本**的免责声明。
    /// 算出来而不是存一个 bool: 声明正文一改, Version 一变, 这里自动变回 false,
    /// 用户会被再问一次 —— 不会出现"点了同意却看到的是另一份文本"。
    /// </summary>
    public bool DisclaimerAccepted => AcceptedDisclaimerVersion >= DisclaimerText.Version;

    // ----------------- 空降助手(社区众筹片段标注) -----------------

    /// <summary>
    /// 自动跳过社区标注的赞助/推广片段(默认**关**)。
    ///
    /// ★ 默认关是硬要求: 开启意味着播放器会为每条视频向第三方标注服务发一次查询。
    ///   虽然内置节点走的是**隐私哈希端点**(只发 sha256(BV) 的前 4 位, 见
    ///   <see cref="SponsorSegmentService"/>), 但这仍然是一次出网行为, 必须由用户自己选。
    /// ★ 关掉之后: 播放器不再自动跳过任何片段, 也不会再向第三方查询。
    /// ★ 与 <see cref="Models.AppSettings.SponsorBlockEnabled"/> 是读写契约。
    /// </summary>
    public bool SponsorBlockEnabled { get; set; }

    /// <summary>
    /// 要跳的片段类别(逗号分隔的服务端 category 原值, 默认 <c>sponsor</c>)。
    ///
    /// ★ 存串而不是枚举集合: 类别表是服务端的数据(见 <see cref="SponsorCategories.All"/>),
    ///   存 id 原值才能对得上; 读写都统一过 <see cref="SponsorCategories.Normalize"/>,
    ///   免得手改坏的配置、或已下线的类别让匹配落空。
    /// ★ 与 <see cref="Models.AppSettings.SponsorBlockCategories"/> 是读写契约。
    /// </summary>
    public string SponsorBlockCategories { get; set; } = SponsorCategories.Default;

    /// <summary>
    /// 自定义标注服务器(默认空 = 用内置主站 + 备用镜像)。
    ///
    /// ★ 只接受 https 地址(见 <see cref="SponsorSegmentService.TryNormalizeServer"/>):
    ///   明文 http 会把 BV 号裸露在链路上, 与"内置节点只发哈希前缀"自相矛盾。
    /// ★ 自建节点走的是老协议(明文 videoID+cid 查询), 所以这里一旦填了地址,
    ///   隐私保护等级就由那台服务器决定 —— 设置页的文案必须说清楚。
    /// ★ 与 <see cref="Models.AppSettings.SponsorBlockServerUrl"/> 是读写契约。
    /// </summary>
    public string SponsorBlockServerUrl { get; set; } = "";

    /// <summary>
    /// 改「自动跳过赞助片段」并落盘。
    /// ★ 需要广播: 已经打开的播放器要立刻停跳/开始跳, 不等下一次换片。
    /// ★ 类别与地址一起落: 三个设置共用一条变更通知(见 <see cref="SponsorBlockChanged"/>)。
    /// </summary>
    public void SetSponsorBlock(bool enabled, string? categoriesCsv, string? serverUrl = null)
    {
        var categories = SponsorCategories.Normalize(categoriesCsv);
        var server = SponsorSegmentService.TryNormalizeServer(serverUrl) ?? "";
        if (SponsorBlockEnabled == enabled &&
            SponsorBlockCategories == categories &&
            SponsorBlockServerUrl == server) return;

        var serverChanged = SponsorBlockServerUrl != server;
        SponsorBlockEnabled = enabled;
        SponsorBlockCategories = categories;
        SponsorBlockServerUrl = server;
        Save();
        if (serverChanged)
        {
            // 换了数据源: 缓存里那些"这个视频没有片段"来自旧节点, 不能拿来回答新节点。
            SponsorSegmentService.Instance.ClearCache();
        }
        SponsorBlockChanged?.Invoke();
    }
}
