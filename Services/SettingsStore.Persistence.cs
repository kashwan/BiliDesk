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
    public void Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOpts);
                if (s != null) ApplySanitized(s);
            }
        }
        catch
        {
            ThemeMode = AppTheme.System;
        }

        // ★ 列数要在 Load 的**最后**同步给 CardWall: 它是个全局静态属性, 卡片墙读的是它而不是设置对象。
        //   漏了这一步的表现是"设置里存着 4 列, 重启后却按宽度自动排" —— 改了像没改。
        Helpers.CardWall.SetFixedColumns(CardColumns);
        // 同理: 缩放倍率也是静态的, 启动时要先落到 UiScale 上, 窗口创建时才会按它施加变换。
        Helpers.UiScale.SetPercent(UiScalePercent);
        // ★ 同理(第六处): 字号/行距落在 UiTextScale 的令牌字典上。**必须在这里先建好字典**,
        //   晚于第一个窗口创建的话, 首帧会用 WPF 的属性默认字号(12)渲染, 然后才跳变一次。
        Helpers.UiTextScale.SetPercent(UiTextScalePercent);
        Helpers.UiTextScale.SetLineSpacing(UiLineSpacingPercent);
        // 同理(第三处静态值): 滚轮速度落在 WheelScroll 的静态字段上, 滚轮事件里直接读 ——
        // 漏了这一步的表现是"设置里存着 250%, 重启后滚轮又变回引擎默认距离"。
        Helpers.WheelScroll.SetPercent(WheelSpeedPercent);
        // ★ 同理(第四处): 下载目录也是静态的(AppPaths.DownloadDir)。漏了这一步的表现是
        //   "设置里明明存着 D:\视频, 重启后下载还是写回 C:\Users\...\Downloads" ——
        //   与列数/缩放/滚轮是同一类错, 所以都放在 Load 的末尾一起同步。
        //   ★ 下载目录**不做文件迁移**: 已下载的视频是用户成品, 不是可再生缓存。
        AppPaths.SetDownloadDir(DownloadDir);
        // 内部缓存根目录固定回数据目录(2026-10-11 起不再暴露给用户, 见 AppPaths.CacheRoot)。
        AppPaths.ResetCacheRoot();
        // ★ 同理(第五处): 界面字体也是静态的(UiFont.Current), 窗口构造时直接读它 ——
        //   漏了这一步的表现是"设置里存着自定义字体, 重启后界面又变回默认字体"。
        Helpers.UiFont.SetFromSettings(UiFontFamily);
    }

    /// <summary>
    /// 把一份(多半来自磁盘的)配置**规范化**后灌进本实例。
    ///
    /// ★ 这里是"读配置"与"写配置"之间**唯一的契约**: 写出去用 <see cref="Snapshot"/>,
    ///   读进来用本方法, 两者的字段清单必须一一对应。以前 Load 与 BuildJson 各手写一遍
    ///   ~30 个字段, 加一个设置项就得记得改两处 —— 漏一处就是"改了存得下、重启却读不回来"。
    ///
    /// ★ 为什么需要"规范化"而不是直接赋值: 磁盘上的 JSON 是**用户可改**的, 也可能是
    ///   更老/更新版本写下的。越界的数字(0% 透明度、0 倍缩放)、已下线的枚举 Id、
    ///   坏掉的转义都会在下游变成难以定位的现象。这里一次性收口。
    /// </summary>
    private void ApplySanitized(AppSettings s)
    {
        ThemeMode = s.ThemeMode;

        // ★★★ 材质迁移(2026-10-06: 旧的"亚克力开关 + 材质变体"合并成一个选择器):
        //   · 新配置带 AcrylicMaterial(可空) ⇒ 校验合法性后直接用;
        //   · **老配置没有这个字段**(null) ⇒ 按旧 boolean 推导:
        //       旧 AcrylicBackground=true  → 旧的材质变体(默认 Acrylic)
        //       旧 AcrylicBackground=false → None(保持"关着")
        //   ★ 少了这条迁移, 老用户会出现两种错: 开着的被关掉, 或没开的被打开。
        AcrylicMaterial = s.AcrylicMaterial is { } m && Enum.IsDefined(typeof(BackdropMaterial), m)
            ? m
            : (s.AcrylicBackground ? BackdropMaterial.Acrylic : BackdropMaterial.None);

        // ★ 必须按**当前范围**夹取: 老配置里可能存在范围外的值(用户实测存着 0%),
        //   不夹的话滑杆会显示成贴着左端、而实际透明度比下限还透 —— 观感与数值对不上。
        AcrylicOpacityLight = Math.Clamp(s.AcrylicOpacityLight, AcrylicOpacityLightMin, AcrylicOpacityLightMax);
        AcrylicOpacityDark = Math.Clamp(s.AcrylicOpacityDark, AcrylicOpacityDarkMin, AcrylicOpacityDarkMax);

        // ★ 列数要夹取: 老配置没有(默认 0=自动), 手改过的可能有越界值。
        //   0 要保留(它的语义是"自动"), 所以只在 >0 时夹。
        CardColumns = s.CardColumns <= 0
            ? 0
            : Math.Clamp(s.CardColumns, Helpers.CardWall.FixedColumnsMin, Helpers.CardWall.FixedColumnsMax);

        // ★ 缩放也要夹取: 老配置没这个字段(默认 100), 手改过的可能有 0/负数/超大值。
        //   0 会让整个界面缩成不可见的点, 必须挡住。
        UiScalePercent = Helpers.UiScale.ClampPercent(s.UiScalePercent <= 0 ? 100 : s.UiScalePercent);

        // ★ 字号/行距同理: 0 或负数(字段缺失/手改坏)回落默认档, 其余夹回范围。
        //   ★ 注意这里用的是 NormalizeStored 而不是 ClampPercent —— 后者会把 0 夹到下限 85,
        //     于是"从没设置过"的用户会拿到 85% 的**比默认更小**的字号, 正是最坏的结果。
        UiTextScalePercent = Helpers.UiTextScale.NormalizeStored(s.UiTextScalePercent);
        UiLineSpacingPercent = Helpers.UiTextScale.NormalizeStoredLineSpacing(s.UiLineSpacingPercent);

        // ★ 滚轮速度同理: 老配置没这个字段(反序列化保持 0)要回落到默认, 手改的越界值夹回范围。
        WheelSpeedPercent = Helpers.WheelScroll.ClampPercent(s.WheelSpeedPercent);

        // 动态页排版: 老配置没这个字段 ⇒ 默认 false(动态卡)。bool 没有越界值, 不需要夹取。
        FollowCardWall = s.FollowCardWall;

        // ★ 下载位置: 老配置没这个字段(默认空串 = 用系统下载文件夹)。
        //   非法/不存在的路径**不写进设置**(回落空串), 免得把脏路径带到 Path.Combine 下游 ——
        //   那种错的表现是"下载一直失败", 很难定位到是这行造成的。
        //   ★ 老配置里的旧字段 CacheRoot **故意不迁移**: 它的值指向用户数据目录下的
        //     imgcache/vcache, 与"下载目录"语义完全不同; 拿来当下载目录会让离线缓存页
        //     突然一个文件都没有(用户以为视频被删了)。宁可让用户重新设一次。
        DownloadDir = AppPaths.NormalizeDir(s.DownloadDir) ?? "";

        // 弹幕各项: 老配置缺字段时靠属性初始化值拿到默认(true / 25), 不需要版本兼容。
        DanmakuEnabled = s.DanmakuEnabled;
        DanmakuAreaPercent = Math.Clamp(s.DanmakuAreaPercent, 25, 100);
        DanmakuSmartFilter = s.DanmakuSmartFilter;
        DanmakuColorful = s.DanmakuColorful;
        DanmakuFilterScroll = s.DanmakuFilterScroll;
        DanmakuFilterFixed = s.DanmakuFilterFixed;
        DanmakuFilterColorful = s.DanmakuFilterColorful;
        DanmakuFilterAdvanced = s.DanmakuFilterAdvanced;

        // ★ 新增的弹幕外观三项(2026-10-12): 老配置没有这些字段, 会拿到属性初始化值
        //   (80 / 100 / 2), 正好就是设计默认值, 不需要版本兼容。
        //   仍要夹取: 手改过的配置可能有越界值(0 / 999), 不夹的话滑杆会贴边而观感与数值对不上。
        DanmakuOpacityPercent = Math.Clamp(s.DanmakuOpacityPercent, 0, 100);
        DanmakuFontScalePercent = Math.Clamp(s.DanmakuFontScalePercent, 50, 300);
        DanmakuSpeedLevel = Math.Clamp(s.DanmakuSpeedLevel,
            Helpers.DanmakuMotion.MinSpeedLevel, Helpers.DanmakuMotion.MaxSpeedLevel);
        // 胶囊底衬(2026-11-05): 纯 bool, 只需防止配置被手改成非布尔 —— 那一律当"开"。
        DanmakuPillBackground = s.DanmakuPillBackground;

        // 列表屏蔽: 老配置没有这些字段 ⇒ 空串 / 空列表 = 不屏蔽, 正是期望的默认。
        // ★ 仍要清洗: 配置可能被手改坏(空项、重复、超长、负 mid),
        //   脏数据会让面板里出现一条删不掉的空标签。
        // ★ 关键词串按"标签墙"的口径清洗(2026-11-20, issue #98): 去空/去重/限长/限条数,
        //   与 FilterService.AddKeywords 的规则一致, 否则界面重建标签时会和配置对不上。
        FilterTitleKeyword = SanitizeFilterKeywords(s.FilterTitleKeyword);
        FilterUpKeyword = SanitizeFilterKeywords(s.FilterUpKeyword);
        FilterBlockedUps = SanitizeBlockedUps(s.FilterBlockedUps);
        FilterBlockedTitles = SanitizeBlockedTitles(s.FilterBlockedTitles);


        // ★ 默认画质要 Normalize: 手改过的配置可能有 0 / 已下线的档位 / 串到别处
        //   的值, 直接流进取流请求会变成一个谁也不认识的 qn(表现为画质莫名其妙)。
        PreferredQualityQn = QualityPreference.Normalize(s.PreferredQualityQn);

        // 推荐来源: 老配置缺字段 ⇒ 初始化值 Web。只接受合法枚举值 ——
        // 手改配置塞进未定义数字时回落 Web, 不让它流到接口分支里变成"既不 Web 也不 App"。
        RecommendSource = Enum.IsDefined(typeof(RecommendSource), s.RecommendSource)
            ? s.RecommendSource
            : RecommendSource.Web;

        // 主题色: 老配置没有这个字段(空串) → 保持默认的 B 站粉
        AccentColor = s.AccentColor ?? "";

        // 界面字体: 老配置没有这个字段(空串) → 保持默认字体栈。
        // ★ 要清洗: 字体可能已被卸载、导入文件可能已丢失/损坏 —— 一律回落默认,
        //   与 DownloadDir 非法路径回落同一思路(不让脏值流到下游)。
        UiFontFamily = Helpers.UiFont.SanitizeStored(s.UiFontFamily);

        // 快捷键(2026-11-28): 只认当前目录里的操作 id, 组合键必须是白名单里的键且不与
        // 系统/其它操作冲突 —— 规范化后的字典写回内存, 让设置页显示与运行时匹配共用一份。
        _ = Helpers.ShortcutMap.Build(s.Shortcuts, out var cleanedShortcuts);
        Shortcuts = cleanedShortcuts;

        // 类别串要 Sanitize: 配置里可能留着本应用不做的 interaction, 或被手改坏 ——
        // 不清掉就会出现"界面上一个都没勾、后台却还在按旧类别跳"的矛盾。
        SponsorBlockEnabled = s.SponsorBlockEnabled;
        SponsorBlockCategories = SponsorCategories.Sanitize(s.SponsorBlockCategories);

        // 以下几项老配置都缺字段, 靠属性初始化值兜底(true / false / 空串), 不需要版本号兼容。
        CloseToTray = s.CloseToTray;
        OpenLinksInExternalBrowser = s.OpenLinksInExternalBrowser;
        AutoCheckUpdate = s.AutoCheckUpdate;
        var mirrorState = ResolveUpdateMirrorState(s);
        UpdateMirrorEnabled = mirrorState.Enabled;
        UpdateMirrorPreset = mirrorState.Preset;
        UpdateMirrorCustom = mirrorState.Custom;
        UpdateMirror = mirrorState.Mirror;
        SkippedVersion = s.SkippedVersion ?? "";
        // 失败提示的节流时间: 未来时间只可能来自改系统时钟/手改配置 ——
        // 留着会让失败提示永久不再出现, 一律归 null(与 UpdateFailurePolicy 的兜底一致)。
        LastUpdateFailureNoticeUtc = s.LastUpdateFailureNoticeUtc is { } noticed
                                     && noticed <= DateTimeOffset.UtcNow.AddMinutes(1)
            ? noticed
            : null;
        NoLogin1080P = s.NoLogin1080P;

        // 崩溃转储(2026-11-28 新增; 2026-11-29 默认改为开): 老配置没有这个字段 ⇒
        // AppSettings 的初始化值 true(默认开), 显式写过 false 的用户仍保持关闭。
        // ★ 只是"用户意图"的记录, 真正落地靠进程内的异常处理器 —— 启动时会按这个值
        //   重新装一次(见 ApplyCrashDumpSetting)。
        CrashDumpEnabled = s.CrashDumpEnabled;

        // ★ CdnManualId 要校验: 老配置里的 Id 可能已从候选表下线,
        //   留着它会让"手动模式"指到一条不存在的线路(见 CdnService.SelectUrlAsync)。
        CdnMode = s.CdnMode;
        CdnManualId = CdnOption.ById(s.CdnManualId)?.Id ?? "";
        // ★★★ 2026-11-21: "自动测速"策略已删除, 旧配置里的 Auto 一律归一成 ServerDefault。
        //   枚举里保留 Auto 成员**只为反序列化不炸**(settings.json 用
        //   JsonStringEnumConverter, 删成员会让整份配置解析失败, 而 Load 是裸 catch
        //   ⇒ 用户所有设置被静默重置)。归一放在这里, 所以不需要额外的迁移标记。
        if (CdnMode == CdnSelectMode.Auto)
            CdnMode = CdnSelectMode.ServerDefault;
        // ★ "手动指定"却没选中任何线路(老配置写坏/用户从未选过)必须归一成默认策略 ——
        //   否则设置页显示"手动指定", 实际 SelectUrlAsync 因为拿不到目标而静默走了别的路,
        //   用户会以为手动设置没生效, 排查时也看不出真相(2026-10-30 实测).
        if (CdnMode == CdnSelectMode.Manual && string.IsNullOrEmpty(CdnManualId))
            CdnMode = CdnSelectMode.ServerDefault;
        BlockPcdn = s.BlockPcdn;

        // 老配置里只有 DisclaimerAccepted(bool)、没有版本号。
        // 那时用户同意的是第 1 版声明, 所以按 1 记 —— 这一版改动后仍会正常再问一次。
        AcceptedDisclaimerVersion = s.DisclaimerVersion > 0
            ? s.DisclaimerVersion
            : (s.DisclaimerAccepted ? 1 : 0);

        // 音量继承: 老配置没这个字段 ⇒ 保持默认 80。越界值夹回 0~100。
        PlayerVolume = Math.Clamp(s.PlayerVolume, 0, 100);

        // 长按倍速的记忆档位(2026-11-28, issue #131): 老配置没这个字段 ⇒ AppSettings 的
        // 初始化值 2.0(与改动前"固定 2x 起步"一致)。非法值一律回落默认 —— 见
        // FastForwardSpeedPolicy.Normalize 的说明(否则 OSD 三档一个都不高亮)。
        FastForwardRate = Helpers.FastForwardSpeedPolicy.Normalize(s.FastForwardRate);

        // 高音质音轨 / 自动续播: 老配置缺字段 ⇒ AppSettings 的初始化值 true(与设计默认一致)。
        PreferHighQualityAudio = s.PreferHighQualityAudio;
        AutoResume = s.AutoResume;

        // 打开视频时显示评论(2026-12-06): 老配置缺字段 ⇒ AppSettings 的初始化值 false(保持原有行为)。
        OpenVideoOnComments = s.OpenVideoOnComments;

        // 显示相关视频(2026-11-14): 老配置缺字段 ⇒ AppSettings 的初始化值 true(保持原有行为)。
        ShowRelatedVideos = s.ShowRelatedVideos;

        // 详情栏展开把手(2026-11-28): 老配置缺字段 ⇒ AppSettings 的初始化值 true(默认开启)。
        ShowInfoExpandGrip = s.ShowInfoExpandGrip;

        // 点楼中楼直接开卡片(2026-12-04): 老配置缺字段 ⇒ false(保持原行为)。
        ThreadClickOpensCard = s.ThreadClickOpensCard;

        // 自动连播(2026-11-19): 老配置缺字段 ⇒ AppSettings 的初始化值 true(默认开启)。
        AutoPlayNext = s.AutoPlayNext;

        // 字幕(2026-11-15): 老配置缺字段 ⇒ 关闭 + 空语言 + 默认字号, 正是"从未用过"的语义。
        // ★ 语言串要清洗: 手改配置可能塞进超长垃圾 —— 存的值会被拿去和轨道的 lan 做
        //   等值比较, 垃圾串只会匹配不上, 没有崩溃风险, 但限长能防配置文件被无限撑大。
        // ★ 字号要夹取: 越界值直接拿去乘会算出离谱字号(0% = 不可见)。
        SubtitleEnabled = s.SubtitleEnabled;
        SubtitleLan = SanitizeSubtitleLan(s.SubtitleLan);
        SubtitleFontPercent = Math.Clamp(s.SubtitleFontPercent,
            SubtitleFontMinPercent, SubtitleFontMaxPercent);

        // 音质档位: 手改配置可能塞进 30251 之外的数字 ⇒ 一律落回「自动」。
        PreferredAudioTier = AudioPreference.Normalize(s.PreferredAudioTier);

        // 播放器窗口大小记忆(2026-11-03 新增): 老配置没有这三个字段 ⇒
        // AppSettings 的初始化值就是"开启 + 尚未记过尺寸(0)", 不需要版本兼容。
        // ★ 宽高必须夹取/丢弃: 手改配置可能塞进负数或离谱值, 直接拿去设 Width 会让窗口
        //   开到屏幕外或抛异常。非法值统一归 0(= 用 XAML 默认尺寸)。
        RememberPlayerWindowSize = s.RememberPlayerWindowSize;
        PlayerWindowWidth = IsValidPlayerWindowSize(s.PlayerWindowWidth, PlayerWindowMinWidth, PlayerWindowMaxWidth)
            ? s.PlayerWindowWidth : 0;
        PlayerWindowHeight = IsValidPlayerWindowSize(s.PlayerWindowHeight, PlayerWindowMinHeight, PlayerWindowMaxHeight)
            ? s.PlayerWindowHeight : 0;
        // 位置记忆(2026-11-07 新增): 老配置没有这两个字段 ⇒ null(= 保持 CenterScreen 居中),
        // 可空类型天然承载"没记过"的语义, 不需要版本兼容。两个坐标必须一起有效,
        // 半新半旧(只落盘成功一个)的情况一律当没记过。
        // ★ 2026-11-14 修笔误: 这里原来写的是 `PlayerWindowTop = PlayerWindowLeft` ——
        //   每次启动读配置都会把 Y 覆盖成 X, 用户摆好的窗口重启后被拉到错误高度
        //   ("窗口记忆不准"的确定性来源之一)。两个坐标各自取自己的值。
        var hasPlayerWindowPos = IsValidPlayerWindowPos(s.PlayerWindowLeft, s.PlayerWindowTop);
        PlayerWindowLeft = hasPlayerWindowPos ? s.PlayerWindowLeft : null;
        PlayerWindowTop = hasPlayerWindowPos ? s.PlayerWindowTop : null;
        // 常规最大化记忆(2026-12-01): 老配置没有该字段 ⇒ false(上次不是最大化), 无需兼容。
        PlayerWindowMaximized = s.PlayerWindowMaximized;

        // 主界面窗口几何(2026-11-20, issue #98): 老配置没有这些字段 ⇒ 开启 + 未记过,
        // 与属性初始化值一致, 不需要版本兼容。清洗规则与播放器逐条对齐。
        RememberMainWindowPlacement = s.RememberMainWindowPlacement;
        MainWindowWidth = IsValidPlayerWindowSize(s.MainWindowWidth, MainWindowMinWidth, PlayerWindowMaxWidth)
            ? s.MainWindowWidth : 0;
        MainWindowHeight = IsValidPlayerWindowSize(s.MainWindowHeight, MainWindowMinHeight, PlayerWindowMaxHeight)
            ? s.MainWindowHeight : 0;
        var hasMainWindowPos = IsValidPlayerWindowPos(s.MainWindowLeft, s.MainWindowTop);
        MainWindowLeft = hasMainWindowPos ? s.MainWindowLeft : null;
        MainWindowTop = hasMainWindowPos ? s.MainWindowTop : null;

        // 网络缓冲: 老配置缺字段 ⇒ AppSettings 的初始化值 1000(与旧版一致)。
        // ★ 这里仍要夹取: 手改配置可能塞进 0(等于关掉缓冲)或十万(白占内存)。
        // ★ 0 不能直接 Math.Clamp 成 300 —— 那会把"坏了的值"悄悄推进最容易卡的那一档。
        NetworkCachingMs = s.NetworkCachingMs <= 0
            ? NetworkCachingDefaultMs
            : Math.Clamp(s.NetworkCachingMs, NetworkCachingMinMs, NetworkCachingMaxMs);

        // 缓冲策略: 老配置缺字段 ⇒ bool 默认 false…但这里的语义默认是**自动**,
        // 所以不能靠反序列化的默认值, 必须显式写(老配置没有该字段时 s.* 就是 false)。
        // ★ JSON 反序列化无法区分"没写"与"写了 false" —— 折衷: 用可空类型接,
        //   null = 老配置没这个字段 = 自动(true)。
        AutoBufferPolicy = s.AutoBufferPolicy ?? true;

        // 硬件解码模式: 未定义的值(手改配置)一律回落默认自动优先硬解,
        // 不让它流到 mpv 里变成非法 --hwdec 值。
        HwdecMode = Enum.IsDefined(typeof(HwdecMode), s.HwdecMode)
            ? s.HwdecMode
            : HwdecMode.AutoSafe;

        // 暂停时保持音频流(mpv --audio-stream-silence); 老配置缺字段 ⇒ false。
        AudioStreamSilence = s.AudioStreamSilence;

        // 平滑播放: 老配置缺字段 ⇒ AppSettings 初始化值 true。
        SmoothMotion = s.SmoothMotion;

        // 上次的搜索类别: 老配置没这个字段 ⇒ 视频(与搜索页初始类别一致)。
        SearchKind = Enum.IsDefined(typeof(ContentKind), s.LastSearchKind)
            ? (ContentKind)s.LastSearchKind
            : ContentKind.Video;
    }

    // ------------------------------------------------------------ 列表屏蔽的清洗

    /// <summary>每类一键屏蔽规则最多存多少条(面板里也不可能有人翻 500 条)</summary>
    private const int MaxFilterRules = 500;

    /// <summary>
    /// 清洗关键词串(2026-11-20, issue #98): 拆词、去空、去重(忽略大小写)、截断超长词、
    /// 限制总条数, 再拼回空格分隔的存储格式。
    /// ★ 规则统一由 <see cref="FilterKeywords"/> 定义, 不在这里另写一份(两处各写必然漂移)。
    /// ★ 存储格式**故意不变**(仍是一个字符串): 老版本读得懂, 降级回去不会丢配置。
    /// </summary>
    private static string SanitizeFilterKeywords(string? raw)
        => FilterKeywords.Join(FilterKeywords.Merge(Array.Empty<string>(), raw));

    /// <summary>
    /// 清洗"一键屏蔽 UP"列表: 去空、去重(UID 优先, 其次同名)、限制长度。
    /// 配置可能被手改坏或来自更早的实验版本, 脏数据会让面板出现删不掉的空标签。
    /// </summary>
    private static List<BlockedUpEntry> SanitizeBlockedUps(List<BlockedUpEntry>? raw)
    {
        var result = new List<BlockedUpEntry>();
        if (raw == null) return result;

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mids = new HashSet<long>();
        foreach (var e in raw)
        {
            if (e == null) continue;

            var name = (e.Name ?? "").Trim();
            if (name.Length > 100) name = name[..100];
            var mid = e.Mid > 0 ? e.Mid : 0;
            if (name.Length == 0 && mid == 0) continue;

            // ★ 先判重再登记: 先 Add 后判重会在"名字重复但 UID 不重复"时把 UID
            //   提前写进集合, 于是后面真正该保留的那条反而被丢掉。
            if (mid > 0 && mids.Contains(mid)) continue;
            if (name.Length > 0 && names.Contains(name)) continue;

            if (mid > 0) mids.Add(mid);
            if (name.Length > 0) names.Add(name);
            result.Add(new BlockedUpEntry { Name = name, Mid = mid });
            if (result.Count >= MaxFilterRules) break;
        }
        return result;
    }

    /// <summary>清洗"一键屏蔽标题"列表: 去空、去重(忽略大小写)、限制长度。</summary>
    private static List<string> SanitizeBlockedTitles(List<string>? raw)
    {
        var result = new List<string>();
        if (raw == null) return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in raw)
        {
            var v = (t ?? "").Trim();
            if (v.Length == 0) continue;
            if (v.Length > 300) v = v[..300];
            if (!seen.Add(v)) continue;

            result.Add(v);
            if (result.Count >= MaxFilterRules) break;
        }
        return result;
    }

    /// <summary>
    /// 列表屏蔽条件被修改后调用: 持久化并广播。
    /// 参数传 null 表示"不改这一项" —— 输入关键词和右键一键屏蔽走的是同一个入口,
    /// 各自只该动自己那一份状态, 顺手把别的项抄一遍很容易漏掉新加的字段。
    /// </summary>
    public void UpdateFilterSettings(
        string? titleKeyword = null,
        string? upKeyword = null,
        IEnumerable<BlockedUpEntry>? blockedUps = null,
        IEnumerable<string>? blockedTitles = null)
    {
        var nextTitle = SanitizeFilterKeywords(titleKeyword ?? FilterTitleKeyword);
        var nextUp = SanitizeFilterKeywords(upKeyword ?? FilterUpKeyword);
        var nextUps = blockedUps != null
            ? SanitizeBlockedUps(blockedUps.ToList())
            : FilterBlockedUps;
        var nextTitles = blockedTitles != null
            ? SanitizeBlockedTitles(blockedTitles.ToList())
            : FilterBlockedTitles;

        var changed = !string.Equals(nextTitle, FilterTitleKeyword, StringComparison.Ordinal)
            || !string.Equals(nextUp, FilterUpKeyword, StringComparison.Ordinal)
            || !SameUps(nextUps, FilterBlockedUps)
            || !SameTitles(nextTitles, FilterBlockedTitles);

        FilterTitleKeyword = nextTitle;
        FilterUpKeyword = nextUp;
        FilterBlockedUps = nextUps;
        FilterBlockedTitles = nextTitles;

        if (changed) Save();
    }

    private static bool SameUps(List<BlockedUpEntry> a, List<BlockedUpEntry> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i].Mid != b[i].Mid) return false;
            if (!string.Equals(a[i].Name, b[i].Name, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    private static bool SameTitles(List<string> a, List<string> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>
    /// 把当前设置拍成一份待落盘的 <see cref="AppSettings"/> 快照(纯内存操作, 微秒级)。
    ///
    /// ★ 与 <see cref="ApplySanitized"/> 成对: 那一边定义"怎么读", 这一边定义"怎么写"。
    ///   新增设置项时两处都要加 —— 这是本类唯一需要成对维护的地方, 所以刻意把两个方法
    ///   挨在一起、字段顺序也保持一致, 便于逐行对照。
    ///
    /// ★ AcrylicBackground 是**派生值**(由 AcrylicMaterial 算出来), 落盘时同步写一份,
    ///   只是为了让用户回退到旧版本时状态不丢; 代码里别再按它判断(见 AppSettings 的说明)。
    /// </summary>
    private AppSettings Snapshot() => new()
    {
        ThemeMode = ThemeMode,
        AcrylicMaterial = AcrylicMaterial,
        AcrylicBackground = AcrylicBackground,
        AcrylicOpacityLight = AcrylicOpacityLight,
        AcrylicOpacityDark = AcrylicOpacityDark,
        CardColumns = CardColumns,
        UiScalePercent = UiScalePercent,
        UiTextScalePercent = UiTextScalePercent,
        UiLineSpacingPercent = UiLineSpacingPercent,
        WheelSpeedPercent = WheelSpeedPercent,
        FollowCardWall = FollowCardWall,
        DownloadDir = DownloadDir,
        DanmakuEnabled = DanmakuEnabled,
        DanmakuAreaPercent = DanmakuAreaPercent,
        DanmakuSmartFilter = DanmakuSmartFilter,
        DanmakuColorful = DanmakuColorful,
        DanmakuFilterScroll = DanmakuFilterScroll,
        DanmakuFilterFixed = DanmakuFilterFixed,
        DanmakuFilterColorful = DanmakuFilterColorful,
        DanmakuFilterAdvanced = DanmakuFilterAdvanced,
        DanmakuOpacityPercent = DanmakuOpacityPercent,
        DanmakuFontScalePercent = DanmakuFontScalePercent,
        DanmakuSpeedLevel = DanmakuSpeedLevel,
        DanmakuPillBackground = DanmakuPillBackground,
        FilterTitleKeyword = FilterTitleKeyword,
        FilterUpKeyword = FilterUpKeyword,
        FilterBlockedUps = FilterBlockedUps,
        FilterBlockedTitles = FilterBlockedTitles,
        PreferredQualityQn = PreferredQualityQn,
        RecommendSource = RecommendSource,
        AccentColor = AccentColor,
        UiFontFamily = UiFontFamily,
        Shortcuts = new Dictionary<string, string>(Shortcuts),
        SponsorBlockEnabled = SponsorBlockEnabled,
        SponsorBlockCategories = SponsorBlockCategories,
        CloseToTray = CloseToTray,
        OpenLinksInExternalBrowser = OpenLinksInExternalBrowser,
        AutoCheckUpdate = AutoCheckUpdate,
        UpdateMirror = UpdateMirror,
        UpdateMirrorEnabled = UpdateMirrorEnabled,
        UpdateMirrorPreset = UpdateMirrorPreset,
        UpdateMirrorCustom = UpdateMirrorCustom,
        SkippedVersion = SkippedVersion,
        LastUpdateFailureNoticeUtc = LastUpdateFailureNoticeUtc,
        NoLogin1080P = NoLogin1080P,
        CrashDumpEnabled = CrashDumpEnabled,
        CdnMode = CdnMode,
        CdnManualId = CdnManualId,
        BlockPcdn = BlockPcdn,
        DisclaimerAccepted = DisclaimerAccepted,
        DisclaimerVersion = AcceptedDisclaimerVersion,
        PlayerVolume = PlayerVolume,
        FastForwardRate = FastForwardRate,
        PreferHighQualityAudio = PreferHighQualityAudio,
        PreferredAudioTier = PreferredAudioTier,
        AutoResume = AutoResume,
        OpenVideoOnComments = OpenVideoOnComments,
        ShowRelatedVideos = ShowRelatedVideos,
        ShowInfoExpandGrip = ShowInfoExpandGrip,
        ThreadClickOpensCard = ThreadClickOpensCard,
        AutoPlayNext = AutoPlayNext,
        SubtitleEnabled = SubtitleEnabled,
        SubtitleLan = SubtitleLan,
        SubtitleFontPercent = SubtitleFontPercent,
        RememberPlayerWindowSize = RememberPlayerWindowSize,
        PlayerWindowWidth = PlayerWindowWidth,
        PlayerWindowHeight = PlayerWindowHeight,
        PlayerWindowLeft = PlayerWindowLeft,
        PlayerWindowTop = PlayerWindowTop,
        PlayerWindowMaximized = PlayerWindowMaximized,
        RememberMainWindowPlacement = RememberMainWindowPlacement,
        MainWindowWidth = MainWindowWidth,
        MainWindowHeight = MainWindowHeight,
        MainWindowLeft = MainWindowLeft,
        MainWindowTop = MainWindowTop,
        NetworkCachingMs = NetworkCachingMs,
        AutoBufferPolicy = AutoBufferPolicy,
        HwdecMode = HwdecMode,
        AudioStreamSilence = AudioStreamSilence,
        SmoothMotion = SmoothMotion,
        LastSearchKind = (int)SearchKind
    };

    /// <summary>
    /// 保存设置。**异步落盘, 合并写入**。
    ///
    /// 为什么不能在这里同步写文件:
    ///   这个方法跑在 UI 线程上, 而它的调用点大多在**对帧率敏感**的路径里 ——
    ///   换肤(ThemeService.SetMode)、拖弹幕区域滑块(每个 tick 一次)、改启动页…
    ///   一次几十字节的 File.WriteAllText 在 SSD 上通常不到 1ms, 但杀软实时扫描/机械盘
    ///   偶发能到几十毫秒, 落在换肤动画的首帧上就是"点一下先卡一下"。
    ///
    /// 做法: 在调用线程上把当前设置**快照**成 JSON(纯内存, 微秒级), 再交给后台线程写。
    /// 写的过程中如果又有变更, 只更新"待写内容", 不重复排任务 —— 连点/连拖时最终只会
    /// 落盘最后一次的值, 磁盘 I/O 次数也从 N 降到 1。
    /// 进程退出前由 App.OnExit 调 Flush 兜住最后一次写。
    /// </summary>
    public void Save()
    {
        var json = BuildJson();
        if (json == null) return;

        lock (_saveGate)
        {
            _pendingJson = json;
            _version++;
            if (_writing) return;
            _writing = true;
        }
        Task.Run(WriteLoop);
    }

    /// <summary>
    /// 同步落盘。给"写完就应该立刻生效、且不在意这点耗时"的场景用 ——
    /// 目前是"同意免责声明"(启动流程里的一道门, 用户点完可能马上就去点关闭键)
    /// 与"记录失败提示的节流时间"(弹窗后进程可能随即被关掉, 见 SetLastUpdateFailureNotice)。
    /// </summary>
    public void SaveNow()
    {
        var json = BuildJson();
        if (json == null) return;
        lock (_saveGate)
        {
            // 让"已经取走旧内容、还没落盘"的后台写失效(见 WriteLoop 的版本校验),
            // 否则那次旧写可能落在这份新内容之后, 把新值覆盖回旧的。
            _version++;
            _pendingJson = null;
        }
        try { WriteAtomic(json); } catch { /* 写入失败不影响使用 */ }
    }

    /// <summary>把当前设置序列化成 JSON(纯内存操作, 微秒级)</summary>
    private string? BuildJson()
    {
        try
        {
            return JsonSerializer.Serialize(Snapshot(), JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    // --- 异步写盘状态 ---
    private readonly object _saveGate = new();
    private string? _pendingJson;
    private bool _writing;

    /// <summary>写入内容的版本号。用于让"已经取走旧内容的后台写"作废(见 WriteLoop)。</summary>
    private int _version;

    /// <summary>
    /// 后台写循环: 有内容就写, 没有就退出并把"在写"标记还给下一个调用者。
    /// 退出前会把"本次写已完成"的信号发给等待者(见 _drained, Flush 用它等在途写落地)。
    /// </summary>
    private void WriteLoop()
    {
        while (true)
        {
            string json;
            int version;
            lock (_saveGate)
            {
                if (_pendingJson == null)
                {
                    _writing = false;
                    SignalDrained();
                    return;
                }
                json = _pendingJson;
                version = _version;
                _pendingJson = null;
            }
            try
            {
                // 取内容到真正落盘之间可能又有更新的内容进来(新的 Save, 或 SaveNow 的同步写) ——
                // 那这次写就已经过时, 跳过它, 免得用旧值把新值覆盖回去。
                // 跳过是安全的: 新内容要么还在 _pendingJson 里(循环下一轮会写), 要么已被 SaveNow 写完。
                if (Volatile.Read(ref _version) != version)
                {
                    SignalDrained();
                    continue;
                }
                WriteAtomic(json);
            }
            catch
            {
                // 写入失败不影响使用
            }
            SignalDrained();
        }
    }

    /// <summary>
    /// "在途写已落地(或已作废)"信号。★ Flush 退出前必须等它, 否则:
    ///   WriteLoop 刚从队列取走内容、正在 File.WriteAllText 写到一半 → 进程退出 →
    ///   settings.json 留下半个文件 → 下次启动 JSON 解析失败 → 用户所有设置回默认。
    /// 用 TCS 而不是 Sleep/轮询: 写完的那一瞬间立刻放行, 退出不多等一毫秒。
    /// </summary>
    private TaskCompletionSource<bool>? _drained;

    /// <summary>唤醒所有等"写净"的调用方。调用方须持 _saveGate。</summary>
    private void SignalDrained()
    {
        if (_drained == null) return;
        var tcs = _drained;
        _drained = null;
        tcs.TrySetResult(true);
    }

    /// <summary>
    /// 同步把所有未落盘的内容写净(进程退出前调用)。
    ///
    /// 2026-11-07 修: 旧版只写 _pendingJson 就返回 —— 如果 WriteLoop 已经取走了内容、
    /// 正在写文件的半路上, 这次退出会把它拦腰砍断, 留下损坏的 JSON(见 _drained 的说明)。
    /// 现在的顺序: ① 作废在途写(版本号+1, 让 WriteLoop 那次写跳过) ② 等它真正退出写循环
    /// ③ 若队列里还有新内容(作废之后又 Save 过), 同步补写一次。
    /// </summary>
    public void Flush()
    {
        Task drainedWait;
        lock (_saveGate)
        {
            // ① 让"已取走、还没写"的后台写作废: 它落盘的话会盖掉这份 pending(或未来的写)
            _version++;
            _pendingJson = null;
            // ② 等 WriteLoop 走完当前这一轮(写完或作废跳过)并退出
            if (_writing)
            {
                _drained ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                drainedWait = _drained.Task;
            }
            else
            {
                return;   // 没有在途写, 队列也空了
            }
        }
        try { drainedWait.Wait(); } catch { /* 等待被中断也要继续补写 */ }

        // ③ 作废期间又有新 Save 进来的话, 这里补上最后一次
        string? json;
        lock (_saveGate)
        {
            json = _pendingJson;
            _pendingJson = null;
        }
        if (json == null) return;
        try { WriteAtomic(json); } catch { /* 退出阶段忽略 */ }
    }

    /// <summary>
    /// 原子写: 先写临时文件再替换。直接覆写 settings.json 的话, 写入瞬间崩溃/断电
    /// 会留下半个文件 —— 下次启动解析失败 = 全部设置回默认。
    /// ★ 2026-11-07 收敛到 Helpers.AtomicFile: 仓库里同一惯用法已有四份, 只留一份。
    /// </summary>
    private static void WriteAtomic(string json) => AtomicFile.WriteAllText(FilePath, json);
}
