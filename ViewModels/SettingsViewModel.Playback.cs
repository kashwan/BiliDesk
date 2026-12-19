using System;
using System.IO;
using System.Linq;
using System.Windows.Input;
using System.Windows.Media;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;
using BiliDesk.Views.Windows;

namespace BiliDesk.ViewModels;

/// <summary>设置页 ViewModel: 外观 + 账户 + 数据 + 关于</summary>
public partial class SettingsViewModel : ObservableObject
{
    /// <summary>
    /// 是否记住播放器窗口大小和位置(默认开, 2026-11-03 新增, 位置 2026-11-07)。
    /// 只记宽高与位置, 不记最大化状态 —— 全屏是临时态, 不该带到下一次启动。
    /// </summary>
    public bool RememberPlayerWindowSize
    {
        get => Svc.Settings.RememberPlayerWindowSize;
        set
        {
            if (value == Svc.Settings.RememberPlayerWindowSize) return;
            Svc.Settings.SetRememberPlayerWindowSize(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(RememberPlayerWindowSizeHint));
        }
    }

    /// <summary>副标题: 说明它记什么、什么时候生效, 以及关掉后的行为</summary>
    public string RememberPlayerWindowSizeHint => Svc.Settings.RememberPlayerWindowSize
        ? "关闭播放器时记住窗口大小和位置, 下次打开沿用"
        : "播放器每次打开都用默认窗口大小并居中显示";

    /// <summary>
    /// 是否记住**主界面**窗口大小和位置(2026-11-20, issue #98)。
    /// ★ 与播放器开关独立: 两者是完全不同的窗口, 用户可能只想让其中一个保持固定。
    /// </summary>
    public bool RememberMainWindowPlacement
    {
        get => Svc.Settings.RememberMainWindowPlacement;
        set
        {
            if (value == Svc.Settings.RememberMainWindowPlacement) return;
            Svc.Settings.SetRememberMainWindowPlacement(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(RememberMainWindowPlacementHint));
        }
    }

    /// <summary>副标题: 同一套"开启后沿用、关闭后回到 XAML 默认"的说法, 两个开关才好对比。</summary>
    public string RememberMainWindowPlacementHint => Svc.Settings.RememberMainWindowPlacement
        ? "退出时记住主界面窗口大小和位置, 下次启动沿用"
        : "主界面每次启动都用默认窗口大小并居中显示";

    // ----------------- 硬件解码(2026-11-22, mpv --hwdec) -----------------

    /// <summary>下拉框显示项; 显式映射到枚举, 不靠"下标=枚举值"(2026-12 移除 D3D12 后枚举 4 是空洞)</summary>
    private static readonly (string Label, HwdecMode Mode)[] HwdecChoices =
    {
        ("自动（优先硬解）", HwdecMode.AutoSafe),
        ("自动（复制）", HwdecMode.AutoCopy),
        ("D3D11", HwdecMode.D3D11Va),
        ("D3D11 (Copy)", HwdecMode.D3D11VaCopy),
        ("NVDEC", HwdecMode.Nvdec),
        ("Vulkan", HwdecMode.Vulkan),
        ("软件解码", HwdecMode.No),
    };

    public string[] HwdecOptions { get; } = HwdecChoices.Select(c => c.Label).ToArray();

    /// <summary>
    /// 当前硬件解码模式(用字符串投影, 理由同 QualitySelected: SettingsStore 没有变化通知)。
    /// ★ 播放器创建时生效: 改完重新打开播放器即可, 不必重启整个应用。
    /// </summary>
    public string HwdecSelected
    {
        get
        {
            var mode = Svc.Settings.HwdecMode;
            foreach (var choice in HwdecChoices)
                if (choice.Mode == mode) return choice.Label;
            return HwdecChoices[0].Label;
        }
        set
        {
            var hit = HwdecChoices.FirstOrDefault(c => c.Label == value);
            if (hit.Label == null) return;

            var mode = hit.Mode;
            if (mode == Svc.Settings.HwdecMode) return;
            Svc.Settings.SetHwdecMode(mode);
            OnPropertyChanged();
            OnPropertyChanged(nameof(HwdecHint));
        }
    }

    /// <summary>说明默认行为与排查方向。</summary>
    public string HwdecHint => Svc.Settings.HwdecMode == HwdecMode.AutoSafe
        ? "更改将在重新打开播放器窗口后生效；自动会优先尝试硬解, 失败回退软解"
        : "更改将在重新打开播放器窗口后生效；显式后端不被显卡/驱动支持时可能只能软解；Vulkan 与 NVDEC 需要显卡支持 Vulkan";

    /// <summary>
    /// 暂停时保持音频流(mpv --audio-stream-silence)。
    /// 默认关; 部分声卡/蓝牙耳机在暂停→恢复时爆音、断连的用户可开。
    /// </summary>
    public bool AudioStreamSilence
    {
        get => Svc.Settings.AudioStreamSilence;
        set
        {
            if (value == Svc.Settings.AudioStreamSilence) return;
            Svc.Settings.AudioStreamSilence = value;
            Svc.Settings.Save();
            OnPropertyChanged();
        }
    }

    public string AudioStreamSilenceHint =>
        "暂停时让音频设备继续输出静音，避免部分声卡/蓝牙耳机在暂停→恢复时爆音或断连；重新打开播放器生效";

    // ----------------- 平滑播放(2026-12) -----------------

    /// <summary>
    /// 平滑播放(video-sync=display-resample + interpolation, 默认开)。
    /// 主要改善 24fps 番剧/影视在 60Hz 屏幕上的 3:2 抖动; 直播自动退回 audio 同步。
    /// </summary>
    public bool SmoothMotion
    {
        get => Svc.Settings.SmoothMotion;
        set
        {
            if (value == Svc.Settings.SmoothMotion) return;
            Svc.Settings.SetSmoothMotion(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(SmoothMotionHint));
        }
    }

    public string SmoothMotionHint => Svc.Settings.SmoothMotion
        ? "24fps 番剧/影视的画面更顺(减少 3:2 抖动); 直播自动关闭插帧。显卡吃力或出现掉帧时可关, 重新打开播放器生效"
        : "已关闭, 按原始帧率呈现; 24fps 内容在高刷新率屏幕上可能有轻微抖动";

    // ----------------- 默认画质 -----------------

    /// <summary>默认画质下拉框的显示项(顺序即 QualityPreference.All 的顺序)</summary>
    public string[] QualityOptions { get; } =
        QualityPreference.All.Select(c => c.Label).ToArray();

    /// <summary>
    /// 当前默认画质(用**字符串投影**, 理由同 CdnModeSelected —— SettingsStore 没有变化通知,
    /// 直接绑 qn 会在别处改动后不刷新)。
    ///
    /// setter 里落盘 + 推自己的通知: 下拉框的 SelectedItem 靠 getter 读回显示文字,
    /// WPF 在 TwoWay 回写后不会重新读一遍 —— 不推通知的话方框里可能停在旧文字上。
    /// </summary>
    public string QualitySelected
    {
        get => QualityPreference.LabelOf(Svc.Settings.PreferredQualityQn);
        set
        {
            var qn = QualityPreference.QnOf(value);
            if (qn == Svc.Settings.PreferredQualityQn) return;
            Svc.Settings.SetPreferredQuality(qn);
            OnPropertyChanged();
            OnPropertyChanged(nameof(QualityHint));
        }
    }

    /// <summary>
    /// 副标题: 把"预先选定 + 不可用时自动降级"这条行为写清楚 ——
    /// 这是本设置项唯一容易误解的地方(用户会以为选了 4K 就一定有 4K)。
    /// </summary>
    public string QualityHint =>
        Svc.Settings.PreferredQualityQn == QualityPreference.AutoQn
            ? "每次起播自动取当前账号可用的最高清晰度(最高到 4K; 杜比视界/HDR/8K 播放器暂不支持, 不在清晰度菜单里)"
            : $"每次起播都请求 {QualityPreference.LabelOf(Svc.Settings.PreferredQualityQn)}; " +
              "该清晰度不存在或没有权限时自动降到可用的下一档";

    // ----------------- 音质(2026-11-06) -----------------

    /// <summary>音质下拉框的显示项(顺序即 AudioPreference.All 的顺序)</summary>
    public string[] AudioTierOptions { get; } =
        AudioPreference.All.Select(AudioPreference.LabelOf).ToArray();

    /// <summary>
    /// 当前音质档位(字符串投影, 理由同 QualitySelected)。
    /// 与播放器控制栏那枚音质按钮读写同一个配置, 两处随时一致。
    /// </summary>
    public string AudioTierSelected
    {
        get => AudioPreference.LabelOf(Svc.Settings.PreferredAudioTier);
        set
        {
            var tier = AudioPreference.Normalize(
                AudioPreference.All.FirstOrDefault(t => AudioPreference.LabelOf(t) == value));
            if (tier == Svc.Settings.PreferredAudioTier) return;
            Svc.Settings.PreferredAudioTier = tier;
            Svc.Settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(AudioTierHint));
        }
    }

    /// <summary>副标题: 说明"只换音轨不换画质"与降级规则</summary>
    public string AudioTierHint =>
        Svc.Settings.PreferredAudioTier == AudioTier.Auto
            ? "有 Hi-Res 无损 / 杜比音轨时优先使用, 否则用可用的最高音质; 普通视频仍是 192K AAC"
            : $"播放器优先使用 {AudioPreference.LabelOf(Svc.Settings.PreferredAudioTier)}; " +
              "该视频没有这一档时自动降到可用音质, 不影响画面清晰度";

    // ----------------- 高音质音轨(2026-11-06) -----------------

    /// <summary>
    /// 优先 Hi-Res 无损 / 杜比音轨。开启后取流请求带 fnval=4048,
    /// 有 30251(FLAC) / 30250(杜比) 时优先使用; 普通视频仍回落到 192K AAC。
    /// </summary>
    public bool PreferHighQualityAudio
    {
        get => Svc.Settings.PreferHighQualityAudio;
        set
        {
            if (value == Svc.Settings.PreferHighQualityAudio) return;
            Svc.Settings.PreferHighQualityAudio = value;
            Svc.Settings.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>副标题: 说清楚"需要大会员且视频本身提供", 避免普通视频没变化被当成开关坏了</summary>
    public string PreferHighQualityAudioHint =>
        "有 Hi-Res 无损 / 杜比音轨时优先使用; 需要大会员且视频本身提供, 普通视频仍是 192K AAC";

    // ----------------- 自动续播(2026-11-06) -----------------

    /// <summary>打开视频时自动跳到此前的本机 / B 站云端进度</summary>
    public bool AutoResume
    {
        get => Svc.Settings.AutoResume;
        set
        {
            if (value == Svc.Settings.AutoResume) return;
            Svc.Settings.AutoResume = value;
            Svc.Settings.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>副标题: 说明关闭后仍然记录, 只是不自动跳</summary>
    public string AutoResumeHint =>
        "打开视频时自动跳到此前的观看进度(本机记录 + B 站云端); 关闭后仍会记录, 只是从头播放";

    /// <summary>打开新视频时先显示评论(2026-12-06)。</summary>
    public bool OpenVideoOnComments
    {
        get => Svc.Settings.OpenVideoOnComments;
        set
        {
            if (value == Svc.Settings.OpenVideoOnComments) return;
            Svc.Settings.OpenVideoOnComments = value;
            Svc.Settings.Save();
            OnPropertyChanged();
        }
    }

    /// <summary>副标题: 说明关闭时的行为与切分P的保留规则</summary>
    public string OpenVideoOnCommentsHint =>
        "关闭时先显示简介。切换分 P 时保留当前标签。";

    /// <summary>「记录评论」: 发表成功的评论是否写入本机评论记录 (默认开)。</summary>
    public bool SaveReply
    {
        get => Svc.Settings.SaveReply;
        set
        {
            if (value == Svc.Settings.SaveReply) return;
            Svc.Settings.SaveReply = value;
            Svc.Settings.Save();
            OnPropertyChanged();
        }
    }

    // ----------------- 点楼中楼直接开卡片(2026-12-04) -----------------

    /// <summary>
    /// 点楼中楼预览框时直接打开图文卡片(默认关)。关 = 保持原行为(右栏展开详情)。
    /// </summary>
    public bool ThreadClickOpensCard
    {
        get => Svc.Settings.ThreadClickOpensCard;
        set
        {
            if (value == Svc.Settings.ThreadClickOpensCard) return;
            Svc.Settings.SetThreadClickOpensCard(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(ThreadClickOpensCardHint));
        }
    }

    public string ThreadClickOpensCardHint => Svc.Settings.ThreadClickOpensCard
        ? "点楼中楼会直接弹出图文卡片(覆盖播放器, 整层楼自动展开)"
        : "点楼中楼在右侧信息栏展开评论详情; 开启后改为直接弹出图文卡片";

    // ----------------- 相关视频(2026-11-14) -----------------

    /// <summary>
    /// 是否在播放器信息栏显示「相关视频」(默认开)。
    /// 关闭后播放器不再请求相关视频接口, 信息栏也不显示那一块。
    /// </summary>
    public bool ShowRelatedVideos
    {
        get => Svc.Settings.ShowRelatedVideos;
        set
        {
            if (value == Svc.Settings.ShowRelatedVideos) return;
            Svc.Settings.SetShowRelatedVideos(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowRelatedVideosHint));
        }
    }

    /// <summary>
    /// 副标题: 说清关闭后的行为(不再请求 + 不再显示 + 简介不再折叠), 以及立即生效。
    /// ★ 简介折叠是为了给相关视频让位置, 两者联动(见 DescFoldPolicy):
    ///   不写明的话, 用户会以为"关掉推荐"与"简介折着"是两件互不相干的事。
    /// </summary>
    public string ShowRelatedVideosHint => Svc.Settings.ShowRelatedVideos
        ? "播放器右侧简介下方显示相关推荐; 关闭后不再加载相关视频, 简介也不再折叠"
        : "已关闭, 播放器不再请求与显示相关视频, 简介整段展开";

    // ----------------- 详情栏展开把手(2026-11-28) -----------------

    /// <summary>
    /// 播放器详情栏左缘那条「展开/收起」把手是否显示(默认开)。
    /// 关掉之后那条窄条不再出现, 右栏保持常规的 400 宽。
    /// </summary>
    public bool ShowInfoExpandGrip
    {
        get => Svc.Settings.ShowInfoExpandGrip;
        set
        {
            if (value == Svc.Settings.ShowInfoExpandGrip) return;
            Svc.Settings.SetShowInfoExpandGrip(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowInfoExpandGripHint));
        }
    }

    /// <summary>
    /// 副标题: 说清这个把手干什么、关掉之后怎么用, 以及立即生效。
    /// ★ 必须写明"关掉只是没有入口, 已展开的仍能按 Esc 收回" —— 否则用户会担心
    ///   关掉开关时万一正处于展开态, 就再也回不到视频了。
    /// </summary>
    public string ShowInfoExpandGripHint => Svc.Settings.ShowInfoExpandGrip
        ? "详情栏左缘显示一条展开把手, 点一下让详情栏(含评论区)铺满整个窗口"
        : "已隐藏该把手; 详情栏保持常规宽度, 已展开的窗口仍可按 Esc 收回";

    // ----------------- 自动连播(2026-11-19) -----------------

    /// <summary>
    /// 播完自动播下一条(默认开)。多P 视频先接下一个 P, 然后是合集/番剧的下一集,
    /// 都没有才接相关视频列表; 换片前有 5 秒倒计时, 可随时取消。
    /// </summary>
    public bool AutoPlayNext
    {
        get => Svc.Settings.AutoPlayNext;
        set
        {
            if (value == Svc.Settings.AutoPlayNext) return;
            Svc.Settings.SetAutoPlayNext(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(AutoPlayNextHint));
        }
    }

    /// <summary>
    /// 副标题: 说清"下一条"从哪来 + 有倒计时可取消。
    /// ★ 必须写明"倒计时可取消": 否则用户会担心"开了就停不下来"。
    /// ★ 也要说明它独立于「显示相关视频」: 关了显示时连播仍然用那份推荐当队列。
    /// </summary>
    public string AutoPlayNextHint => Svc.Settings.AutoPlayNext
        ? "播完后 5 秒自动播下一条: 多P 视频先接下一个 P, 再接合集/番剧的下一集, 都没有才播相关视频; 倒计时中可随时取消"
        : "已关闭; 播完后停在「已播完」, 需要自己点下一条";

    // ----------------- 字幕(2026-11-15) -----------------

    /// <summary>有字幕的视频自动显示(默认关; 在播放器点一次 CC 也会记住)</summary>
    public bool SubtitleEnabled
    {
        get => Svc.Settings.SubtitleEnabled;
        set
        {
            if (value == Svc.Settings.SubtitleEnabled) return;
            Svc.Settings.UpdateSubtitleSettings(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(SubtitleEnabledHint));
        }
    }

    /// <summary>副标题: 说清"AI 字幕需要登录"这个最常见的困惑</summary>
    public string SubtitleEnabledHint => Svc.Settings.SubtitleEnabled
        ? "有字幕的视频自动显示(优先上次选择的语言); AI 字幕需要登录后才能获取"
        : "已关闭; 在播放器点「CC」或按 C 键可临时开启, 开过的语言会被记住";

    /// <summary>字幕字号缩放(80~160)。即时生效, 播放中的字幕立刻跟着变。</summary>
    public int SubtitleFontPercent
    {
        get => Svc.Settings.SubtitleFontPercent;
        set
        {
            if (value == Svc.Settings.SubtitleFontPercent) return;
            Svc.Settings.SetSubtitleFontPercent(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(SubtitleFontText));
        }
    }

    public string SubtitleFontText
    {
        get
        {
            var p = SubtitleFontPercent;
            if (p == 100) return "默认大小";
            return p > 100 ? $"放大到 {p}%" : $"缩小到 {p}%";
        }
    }

    public int SubtitleFontMin => Services.SettingsStore.SubtitleFontMinPercent;
    public int SubtitleFontMax => Services.SettingsStore.SubtitleFontMaxPercent;

    // ----------------- 起播缓冲(网络缓存) -----------------

    /// <summary>
    /// 缓冲策略下拉框的显示项: 自动(按带宽挑值) / 手动(固定值)。
    /// 顺序即 CdnSelectMode…不对, 是 BufferPolicy 的语义顺序, 取值 = index 0 自动 / 1 手动。
    /// </summary>
    public string[] BufferPolicyOptions { get; } = { "自动(推荐)", "手动" };

    /// <summary>当前缓冲策略(字符串投影, 理由同 CdnModeSelected —— 设置对象没有变化通知)</summary>
    public string BufferPolicySelected
    {
        get => BufferPolicyOptions[Svc.Settings.AutoBufferPolicy ? 0 : 1];
        set
        {
            var idx = Array.IndexOf(BufferPolicyOptions, value);
            if (idx < 0) return;
            var auto = idx == 0;
            if (auto == Svc.Settings.AutoBufferPolicy) return;
            Svc.Settings.SetAutoBufferPolicy(auto);
            OnPropertyChanged();
            OnPropertyChanged(nameof(BufferPolicyHint));
            OnPropertyChanged(nameof(CanPickNetworkCaching));
        }
    }

    /// <summary>
    /// 副标题: 写清自动档的实际分档与手动档的语义。
    /// ★ 2026-12 更正: 自动档不再按 CDN 测速(那个策略已删除), 实际是点播 1s /
    ///   直播 2s / 听视频 2s, 再叠加同线路卡顿加深 1s。
    /// </summary>
    public string BufferPolicyHint =>
        Svc.Settings.AutoBufferPolicy
            ? "自动档: 点播 1 秒、直播 2 秒、听视频 2 秒; 同一线路反复卡顿时自动加深 1 秒, 下一条视频生效"
            : $"恒用下面设置的固定预读秒数 · 当前 {Svc.Settings.NetworkCachingMs}ms, 下一条视频生效";

    /// <summary>手动缓冲值下拉框只在手动档可用(自动档置灰但保留可见, 同 CanPickCdn 的做法)</summary>
    public bool CanPickNetworkCaching => !Svc.Settings.AutoBufferPolicy;

    /// <summary>
    /// 网络缓冲的可选档位(文字 + 毫秒)。顺序即下拉框顺序: 从"最小/最省"到"最抗抖动"。
    /// ★ 值为 300/500/1000/3000, 与 SettingsStore.NetworkCachingMin/Max 的夹取范围一致。
    /// </summary>
    private static readonly (string Label, int Ms)[] NetworkCachingChoices =
    {
        ("300ms · 最小", 300),
        ("500ms · 偏小", 500),
        ("1000ms · 默认", 1000),
        ("3000ms · 弱网", 3000),
    };

    /// <summary>网络缓冲下拉框的显示项</summary>
    public string[] NetworkCachingOptions { get; } =
        NetworkCachingChoices.Select(c => c.Label).ToArray();

    /// <summary>
    /// 当前网络缓冲(字符串投影, 理由同 CdnModeSelected)。落盘走 SetNetworkCaching,
    /// 它在读取时已经夹到合法范围, 所以这里不会出现"选了个不存在的档"。
    /// </summary>
    public string NetworkCachingSelected
    {
        get
        {
            foreach (var c in NetworkCachingChoices)
                if (c.Ms == Svc.Settings.NetworkCachingMs) return c.Label;
            return NetworkCachingChoices[2].Label;   // 越界值(手改配置)显示默认档
        }
        set
        {
            var hit = NetworkCachingChoices.FirstOrDefault(c => c.Label == value);
            if (hit.Label == null) return;
            if (hit.Ms == Svc.Settings.NetworkCachingMs) return;
            Svc.Settings.SetNetworkCaching(hit.Ms);
            OnPropertyChanged();
            OnPropertyChanged(nameof(NetworkCachingHint));
        }
    }

    /// <summary>
    /// 副标题: 说清它是"抗抖动余量"而不是"起播开关" —— 实测起播阶段 300/3000 几乎测不出差别
    /// (见 SettingsStore.NetworkCachingMs 的说明), 不写清楚会让人以为调小就能秒开。
    /// 自动档时这个值只是"手动时的预选项", 提示里要交代清楚。
    /// </summary>
    public string NetworkCachingHint =>
        $"固定预读缓冲(手动档生效): 越大越抗网络抖动, 越小越省内存 · 当前 {Svc.Settings.NetworkCachingMs}ms, 下一条视频生效";

    // ----------------- CDN(线路)设置 -----------------
    // 逻辑见 Services/CdnService.cs; 实测依据见该文件顶部注释

    /// <summary>
    /// 线路策略下拉框的显示项。
    /// ★ 2026-11-21: "自动测速"已删除(见 CdnService 顶注), 只剩这两项。
    ///   取值与 <see cref="CdnSelectMode"/> 的数值**不再对应**, 所以下面用显式映射,
    ///   不要再用 `(CdnSelectMode)idx` —— 那个下标玩法正是漏改一处就静默错位的地方。
    /// </summary>
    private static readonly (string Label, CdnSelectMode Mode)[] CdnModeChoices =
    {
        ("跟随服务端", CdnSelectMode.ServerDefault),
        ("手动指定", CdnSelectMode.Manual),
    };

    /// <summary>线路策略下拉框的显示项</summary>
    public string[] CdnModeOptions { get; } = CdnModeChoices.Select(c => c.Label).ToArray();

    /// <summary>当前策略(用字符串投影, 理由同 ThemeSelected —— 服务对象没有变化通知)</summary>
    public string CdnModeSelected
    {
        get
        {
            foreach (var c in CdnModeChoices)
                if (c.Mode == Svc.Settings.CdnMode) return c.Label;
            return CdnModeChoices[0].Label;   // Auto(旧配置残留)显示成默认项
        }
        set
        {
            var hit = CdnModeChoices.FirstOrDefault(c => c.Label == value);
            if (hit.Label == null) return;
            if (hit.Mode == Svc.Settings.CdnMode) return;
            Svc.Settings.SetCdn(hit.Mode, Svc.Settings.CdnManualId, Svc.Settings.BlockPcdn);
            RaiseCdnChanged();
        }
    }

    /// <summary>可选 CDN 的名字列表(下拉框数据源)</summary>
    public string[] CdnHostOptions { get; } = CdnOption.All.Select(o => o.Name).ToArray();

    /// <summary>
    /// 手动模式下选中的 CDN 名。
    /// 老配置里 Id 已失效时 CdnManualId 是空串 → 下拉框落到第一项(不显示空白)。
    /// </summary>
    public string CdnHostSelected
    {
        get
        {
            var cur = CdnOption.ById(Svc.Settings.CdnManualId);
            return cur?.Name ?? CdnOption.All[0].Name;
        }
        set
        {
            var opt = CdnOption.All.FirstOrDefault(o => o.Name == value);
            if (opt == null || opt.Id == Svc.Settings.CdnManualId) return;
            Svc.Settings.SetCdn(Svc.Settings.CdnMode, opt.Id, Svc.Settings.BlockPcdn);
            RaiseCdnChanged();
        }
    }

    /// <summary>
    /// 手动选择的下拉框是否可用 —— 只有"手动指定"模式下才让它可点。
    /// 置灰而不是隐藏: 用户要能看见"有这么个选项、只是当前模式用不到"。
    /// </summary>
    public bool CanPickCdn => Svc.Settings.CdnMode == CdnSelectMode.Manual;

    /// <summary>屏蔽 PCDN(点对点分发)</summary>
    public bool BlockPcdn
    {
        get => Svc.Settings.BlockPcdn;
        set
        {
            if (value == Svc.Settings.BlockPcdn) return;
            Svc.Settings.SetCdn(Svc.Settings.CdnMode, Svc.Settings.CdnManualId, value);
            RaiseCdnChanged();
        }
    }

    /// <summary>CDN 相关属性整组刷新(切换模式会影响联动项, 一次全推开免漏)</summary>
    private void RaiseCdnChanged()
    {
        OnPropertyChanged(nameof(CdnModeSelected));
        OnPropertyChanged(nameof(CdnHostSelected));
        OnPropertyChanged(nameof(CanPickCdn));
        OnPropertyChanged(nameof(BlockPcdn));
    }
}
