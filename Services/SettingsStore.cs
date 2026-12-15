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
    public static SettingsStore Instance { get; } = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static string FilePath => Path.Combine(AppPaths.DataDir, "settings.json");


    /// <summary>主界面窗口记忆尺寸的合法下限(与 MainWindow.xaml 的 MinWidth/MinHeight 一致)</summary>
    public const int MainWindowMinWidth = 840;

    /// <inheritdoc cref="MainWindowMinWidth"/>
    public const int MainWindowMinHeight = 660;

    /// <summary>播放器窗口记忆尺寸的合法下限(与 PlayerWindow 的 FillWindowMin 一致, 防止存入不可用的小窗)</summary>
    public const int PlayerWindowMinWidth = 320;

    /// <inheritdoc cref="PlayerWindowMinWidth"/>
    public const int PlayerWindowMinHeight = 200;

    /// <summary>播放器窗口记忆尺寸的上限: 手改配置可能塞进离谱值, 挡住避免下次开到屏幕外</summary>
    public const int PlayerWindowMaxWidth = 10000;

    /// <inheritdoc cref="PlayerWindowMaxWidth"/>
    public const int PlayerWindowMaxHeight = 10000;

    /// <summary>
    /// 播放器窗口记忆坐标的绝对值上限。真实多屏布局的虚拟桌面坐标远到不了这个量级
    /// (±32768 是 Win32 坐标的硬边界), 它只用来拦手改配置塞进的离谱值。
    /// </summary>
    public const int PlayerWindowPosLimit = 100000;

    /// <summary>
    /// 图片查看器窗口记忆尺寸的合法下限(与 ImagePreviewWindow.xaml 的 MinWidth/MinHeight 一致)。
    /// ★ 上限直接复用播放器那组(<see cref="PlayerWindowMaxWidth"/> / <see cref="PlayerWindowMaxHeight"/>)
    ///   与 <see cref="PlayerWindowPosLimit"/>: 两个窗口的合法区间本来就一样, 各写一份只会漂移。
    /// </summary>
    public const int ImageViewerWindowMinWidth = 480;

    /// <inheritdoc cref="ImageViewerWindowMinWidth"/>
    public const int ImageViewerWindowMinHeight = 340;


    /// <summary>设置变更通知(播放器等运行中的界面据此同步)</summary>
    public event Action? DanmakuSettingsChanged;

    /// <summary>
    /// 推荐来源变更。首页据此清掉旧列表、重置游标并按新来源重新拉一次 ——
    /// 不通知的话用户切完算法还得自己点刷新才生效, 看起来像"改了没用"。
    /// </summary>
    public event Action? RecommendSourceChanged;

    /// <summary>全局亚克力开关变化。所有已打开的窗口据此重设背景(见 FluentWindow.ApplyChrome)</summary>
    public event Action? AcrylicChanged;

    /// <summary>
    /// 「显示相关视频」开关变更。已打开的播放器据此立即隐藏 / 重新加载信息栏里的相关视频 ——
    /// 不广播的话用户改完设置得重开视频才生效, 看起来像开关没作用。
    /// </summary>
    public event Action? RelatedVideosChanged;

    /// <summary>
    /// 「自动连播」开关变更(2026-11-19)。已打开的播放器据此：
    ///   · 关掉 ⇒ 立刻取消正在跑的倒计时并作废播放队列;
    ///   · 打开 ⇒ 若当前是刚播过的视频(队列还没建), 补取一次相关视频当固定队列。
    /// 不广播的话用户改完设置得重开视频才生效, 看起来像开关没作用。
    /// </summary>
    public event Action? AutoPlayNextChanged;

    /// <summary>
    /// 「详情栏展开把手」开关变更(2026-11-28)。已打开的播放器据此立即显示 / 隐藏那条把手 ——
    /// 不广播的话用户改完设置得重开视频才生效, 看起来像开关没作用。
    /// </summary>
    public event Action? InfoExpandGripChanged;

    /// <summary>
    /// 「跳过赞助片段」三个设置(开关 / 类别 / 自定义服务器)变更。
    ///
    /// ★ 需要广播: 已打开的播放器要**立刻**重算该跳的片段(用手里已有的原始数据重算,
    ///   不产生新请求), 关掉开关时还要当场收起提示条 ——
    ///   不广播的话用户改完设置得重开视频才生效。
    /// </summary>
    public event Action? SponsorBlockChanged;


}
