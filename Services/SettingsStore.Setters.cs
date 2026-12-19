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
    /// <summary>改播放器浮层配色并落盘</summary>
    public void SetPlayerChromeTheme(PlayerChromeTheme mode)
    {
        if (PlayerChromeTheme == mode) return;
        PlayerChromeTheme = mode;
        Save();
    }

    /// <summary>改"关闭时最小化到托盘"并落盘</summary>
    public void SetCloseToTray(bool value)
    {
        if (CloseToTray == value) return;
        CloseToTray = value;
        Save();
    }

    /// <summary>
    /// 改"显示相关视频"并落盘。
    /// ★ 需要广播: 已经打开的播放器要立即隐藏 / 重新加载相关视频, 不能等下一次换片。
    /// </summary>
    /// <summary>
    /// 改骨架屏动效档位并落盘。
    ///
    /// ★ 不广播事件: 每个 <see cref="Views.Controls.SkeletonHost"/> 在"该不该播动效"时
    ///   现读本属性(<c>SkeletonPolicy.ShouldAnimate(Svc.Settings.SkeletonMotionMode, ...)</c>),
    ///   下一次显形/呼吸重启就自动生效 —— 骨架只存在于加载期间(通常一两秒),
    ///   为了"改设置的瞬间连正在跑的那一轮呼吸也换档"去维护一个全局订阅表不值得。
    /// </summary>
    public void SetSkeletonMotionMode(SkeletonMotionMode mode)
    {
        if (SkeletonMotionMode == mode) return;
        SkeletonMotionMode = mode;
        Save();
    }

    public void SetShowRelatedVideos(bool value)
    {
        if (ShowRelatedVideos == value) return;
        ShowRelatedVideos = value;
        Save();
        RelatedVideosChanged?.Invoke();
    }

    /// <summary>
    /// 改「自动连播」并落盘。
    /// ★ 需要广播: 已经打开的播放器要立刻收掉/补上连播队列, 不能等下一次换片。
    /// </summary>
    public void SetAutoPlayNext(bool value)
    {
        if (AutoPlayNext == value) return;
        AutoPlayNext = value;
        Save();
        AutoPlayNextChanged?.Invoke();
    }

    /// <summary>
    /// 改「详情栏展开把手」并落盘。
    /// ★ 需要广播: 已经打开的播放器要立刻显示/隐藏那条把手, 不能等下一次换片。
    /// </summary>
    public void SetShowInfoExpandGrip(bool value)
    {
        if (ShowInfoExpandGrip == value) return;
        ShowInfoExpandGrip = value;
        Save();
        InfoExpandGripChanged?.Invoke();
    }

    /// <summary>
    /// 改「点楼中楼直接开卡片」并落盘。
    /// ★ 不需要广播: 行为在点击那一刻读 <see cref="ThreadClickOpensCard"/>, 改完立即生效。
    /// </summary>
    public void SetThreadClickOpensCard(bool value)
    {
        if (ThreadClickOpensCard == value) return;
        ThreadClickOpensCard = value;
        Save();
    }

    /// <summary>
    /// 字幕设置变更。播放器据此即时同步(开关状态/当前语言/字号)。
    /// ★ 与 DanmakuSettingsChanged 同款语义: 设置页改动要立刻反映到正在播放的窗口。
    /// </summary>
    public event Action? SubtitleSettingsChanged;

    /// <summary>语言串的清洗: 去空白、限长。空/超长一律归空串(= 没选过)。</summary>
    private static string SanitizeSubtitleLan(string? lan)
    {
        var v = (lan ?? "").Trim();
        return v.Length is > 0 and <= 64 ? v : "";
    }

    /// <summary>
    /// 改字幕开关/语言偏好并落盘(播放器的弹层与设置页共用这一个入口)。
    /// ★ 两个参数都允许传 null = "保持不变" —— 调用方只改其中一项时不必把另一项也读出来。
    /// ★ 广播不带具体值: 订阅方(播放器)自己读设置即可, 免得签名跟着字段清单膨胀。
    /// </summary>
    public void UpdateSubtitleSettings(bool? enabled = null, string? lan = null)
    {
        var changed = false;
        if (enabled.HasValue && SubtitleEnabled != enabled.Value)
        {
            SubtitleEnabled = enabled.Value;
            changed = true;
        }
        if (lan != null)
        {
            var next = SanitizeSubtitleLan(lan);
            if (!string.Equals(SubtitleLan, next, StringComparison.Ordinal))
            {
                SubtitleLan = next;
                changed = true;
            }
        }
        if (!changed) return;
        Save();
        SubtitleSettingsChanged?.Invoke();
    }

    /// <summary>改字幕字号并落盘。越界值夹回合法区间(与弹层滑杆/设置页滑杆同一套上下限)。</summary>
    public void SetSubtitleFontPercent(int percent)
    {
        var v = Math.Clamp(percent, SubtitleFontMinPercent, SubtitleFontMaxPercent);
        if (SubtitleFontPercent == v) return;
        SubtitleFontPercent = v;
        Save();
        SubtitleSettingsChanged?.Invoke();
    }

    /// <summary>改"自动检查更新"并落盘</summary>
    public void SetAutoCheckUpdate(bool value)
    {
        if (AutoCheckUpdate == value) return;
        AutoCheckUpdate = value;
        Save();
    }

    private static bool IsHttpUrl(string value) =>
        value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    /// <summary>镜像预设 → 前缀(自定义取手填地址; 未知预设/空地址/非 http(s) = 直连)</summary>
    public static string ResolveUpdateMirrorPrefix(string? preset, string? custom) => (preset ?? "").Trim() switch
    {
        "gh-proxy" => "https://gh-proxy.com/",
        "自定义" => IsHttpUrl((custom ?? "").Trim()) ? (custom ?? "").Trim() : "",
        _ => ""
    };

    /// <summary>
    /// 把(可能来自旧配置的)镜像字段规范化为 开关/预设/自定义地址/生效前缀。
    /// 抽成纯函数: 迁移规则微妙, 单测要能覆盖旧值命中预设、未知值落自定义、空值直连、非法地址直连。
    /// </summary>
    public static (bool Enabled, string Preset, string Custom, string Mirror)
        ResolveUpdateMirrorState(AppSettings s)
    {
        var preset = s.UpdateMirrorPreset is "gh-proxy" or "自定义"
            ? s.UpdateMirrorPreset
            : "";
        var custom = (s.UpdateMirrorCustom ?? "").Trim();
        var legacy = (s.UpdateMirror ?? "").Trim();
        var enabled = s.UpdateMirrorEnabled;
        if (preset.Length == 0 || (!enabled && legacy.Length > 0))
        {
            // 旧配置只有 UpdateMirror: 迁移成开关+预设/自定义, 原行为不变
            preset = legacy switch
            {
                "" => "gh-proxy",
                "https://gh-proxy.com/" or "https://gh-proxy.com" => "gh-proxy",
                // 已下线的 ghfast / ghproxy: 老配置若还写着它们的地址, 迁移到唯一可用的 gh-proxy, 免得停在死镜像上
                "https://ghfast.top/" or "https://ghfast.top"
                    or "https://ghproxy.net/" or "https://ghproxy.net" => "gh-proxy",
                _ => "自定义"
            };
            custom = preset == "自定义" ? legacy : "";
            enabled = legacy.Length > 0;
        }
        var mirror = enabled ? ResolveUpdateMirrorPrefix(preset, custom) : "";
        return (enabled, preset, custom, mirror);
    }

    /// <summary>改更新镜像配置并落盘(开关 + 预设 + 自定义地址); UpdateMirror 只存解析后的生效值</summary>
    public void SetUpdateMirror(bool enabled, string preset, string custom)
    {
        var nextPreset = preset is "gh-proxy" or "自定义" ? preset : "gh-proxy";
        var nextCustom = (custom ?? "").Trim();
        var nextMirror = enabled ? ResolveUpdateMirrorPrefix(nextPreset, nextCustom) : "";
        if (UpdateMirrorEnabled == enabled && UpdateMirrorPreset == nextPreset
            && UpdateMirrorCustom == nextCustom && UpdateMirror == nextMirror) return;
        UpdateMirrorEnabled = enabled;
        UpdateMirrorPreset = nextPreset;
        UpdateMirrorCustom = nextCustom;
        UpdateMirror = nextMirror;
        Save();
    }

    /// <summary>记下"跳过此版本"并落盘。只对自动检查生效(见 UpdateChecker.AutoCheckAsync)。</summary>
    public void SetSkippedVersion(string version)
    {
        var next = version ?? "";
        if (string.Equals(SkippedVersion, next, StringComparison.Ordinal)) return;
        SkippedVersion = next;
        Save();
    }

    /// <summary>
    /// 记下"失败提示窗已弹出"的时间并落盘(节流用, 见 UpdateChecker.NotifyFailureAsync)。
    /// ★ 用 SaveNow 而不是异步 Save: 弹出提示窗之后进程随时可能被用户关掉/强杀,
    ///   节流时间必须已经躺在磁盘上, 否则下次启动会马上再被同一个失败打扰一次。
    ///   这条路径一天最多走一次, 一次同步写盘(约 1ms)不值得为它做异步。
    /// </summary>
    public void SetLastUpdateFailureNotice(DateTimeOffset whenUtc)
    {
        LastUpdateFailureNoticeUtc = whenUtc.ToUniversalTime();
        SaveNow();
    }

    /// <summary>
    /// 改"免登录 1080P"并落盘。
    /// 不需要广播事件: 该开关只在下一次取流时被读取(ApiClient.ApplyTryLook),
    /// 播放中的视频不会因为改它而中断 —— 用户想立刻生效, 换一集/重进即可。
    /// </summary>
    public void SetNoLogin1080P(bool value)
    {
        if (NoLogin1080P == value) return;
        NoLogin1080P = value;
        Save();
    }

    /// <summary>
    /// 改「崩溃转储」开关并落盘, **同时立刻登记/移除转储配置**。
    ///
    /// ★ 2026-12-06 起转储由 .NET 运行时 createdump 实现(见 <see cref="CrashDumpService"/>),
    ///   它只认**进程启动前**的环境变量 —— 所以打开/关闭本项都是"下次启动生效";
    ///   设置页会明确提示用户重启。设置项只记录"用户想不想要", 启动时由
    ///   <see cref="ApplyCrashDumpSetting"/> 按它重新落地。
    ///
    /// ★ 装不上(权限/目录不可写)不能把设置改回去:
    ///   设置项记着用户的意图, 下次启动还会再试一次(见 <see cref="ApplyCrashDumpSetting"/>)。
    /// ★ 返回值是"配置是否真的落地了" —— 调用方(设置页)据此提示用户,
    ///   而不是让界面显示"已开启"却什么都没发生。
    /// </summary>
    public bool SetCrashDumpEnabled(bool value)
    {
        if (CrashDumpEnabled == value) return ApplyCrashDumpSetting();
        CrashDumpEnabled = value;
        Save();
        return ApplyCrashDumpSetting();
    }

    /// <summary>
    /// 按当前设置值把崩溃转储配置落地(启动时调一次)。
    ///
    /// ★ 为什么启动时要再落一次:
    ///   ① 用户可能在别的程序里改过/删过注册表项, 那时"设置显示开着但实际没开";
    ///   ② createdump 的启用状态由**本进程启动时的环境变量**决定, 重启后必须重新判断。
    ///   ⇒ 每次启动都按设置重新落地一次。
    /// </summary>
    public bool ApplyCrashDumpSetting()
    {
        try
        {
            if (CrashDumpEnabled)
                CrashDumpService.Enable(CrashDumpService.DefaultDumpDirectory);
            else
                CrashDumpService.Disable();
            return true;
        }
        catch (Exception ex)
        {
            // 装不上就记一笔: 用户反馈"开了没转储"时, 这里能看出原因
            App.ReportError(ex);
            return false;
        }
    }

    /// <summary>
    /// 改"默认画质"并落盘。
    ///
    /// ★ 不需要广播事件: 它只在**取流那一刻**被读(播放器 ResetForNewMedia 快照给 _currentQn,
    ///   以及 ApiClient.GetPlayUrlAsync 的降级判定), 播放中的视频不会因为改它而中断 ——
    ///   要立刻生效, 换一集/重进即可。这与"免登录 1080P"同款(见 SetNoLogin1080P)。
    ///
    /// 非法档位(Normalize 之后与现值相同)直接 return, 不写盘: 下拉框回写时可能把一个
    /// 表外的值送进来, 落盘一个表外值会让下次启动的 Normalize 白跑一趟。
    /// </summary>
    public void SetPreferredQuality(int qn)
    {
        var next = QualityPreference.Normalize(qn);
        if (PreferredQualityQn == next) return;
        PreferredQualityQn = next;
        Save();
    }

    /// <summary>
    /// 切换**窗口背景材质**并落盘, 广播给所有已打开的窗口。
    ///
    /// ★ 2026-10-06 起这一个方法同时承担"开关 + 变体选择"(四种材质平级):
    ///   传 <see cref="BackdropMaterial.None"/> 就是关闭。
    ///   ⇒ 原来那个 SetAcrylic(bool) 已删除 —— 两个入口并存迟早出现"开关说开、材质说无"的矛盾。
    /// ★ 必须走事件(不能只改资源字典): 材质要动窗口的**原生合成属性**(DWM),
    ///   每个窗口都得自己重下一次。
    /// </summary>
    public void SetAcrylicMaterial(BackdropMaterial material)
    {
        // 非法枚举值挡在这里: 否则会下发一个 DWM 不认识的 DWMSBT, 材质静默不生效
        if (!Enum.IsDefined(typeof(BackdropMaterial), material)) return;
        if (AcrylicMaterial == material) return;
        AcrylicMaterial = material;
        Save();
        AcrylicChanged?.Invoke();
    }

    /// <summary>
    /// 设置卡片页列数(0 = 自动)并落盘, 广播给所有窗口。
    /// ★ 它不是"改个资源"那种轻量变更: 列数写进 Helpers.CardWall 的静态属性后,
    ///   所有已存在的卡片墙都要**立刻重算**, 所以这里调 CardWall.SetFixedColumns(它内部会 RefreshAll)。
    /// </summary>
    public void SetCardColumns(int columns)
    {
        var v = columns <= 0 ? 0 : Math.Clamp(columns, Helpers.CardWall.FixedColumnsMin, Helpers.CardWall.FixedColumnsMax);
        if (CardColumns == v) return;
        CardColumns = v;
        Helpers.CardWall.SetFixedColumns(v);
        Save();
        LayoutChanged?.Invoke();
    }

    /// <summary>
    /// 设置软件缩放百分比并落盘, 广播给所有窗口。
    /// ★ 与列数同理: 倍率落在静态的 <see cref="Helpers.UiScale"/> 上, 各窗口的根元素
    ///   各自持有 LayoutTransform, 所以必须通知每个窗口重新施加一次(见 FluentWindow.OnLayoutChanged)。
    /// </summary>
    public void SetUiScalePercent(int percent)
    {
        var v = Helpers.UiScale.ClampPercent(percent);
        if (UiScalePercent == v) return;
        UiScalePercent = v;
        Helpers.UiScale.SetPercent(v);
        Save();
        LayoutChanged?.Invoke();
    }

    /// <summary>
    /// 设置界面**文字**缩放百分比并落盘。
    ///
    /// ★ **不需要** LayoutChanged 广播(与软件缩放不同): 生效值落在 UiTextScale 的令牌字典里,
    ///   而 XAML 用的是 DynamicResource —— 字典一改值, 所有引用它的元素自动重新解析。
    ///   这比"逐窗口重排"既快又完整(未创建的窗口也天然是新字号)。
    /// ★ 但**需要** UiTextScale.Changed: 限行高度(<see cref="Helpers.UiTextScale.ClampHeightKey"/>)
    ///   和设置页说明文字不是纯 DynamicResource 能覆盖的, 它们要重算。
    /// </summary>
    public void SetUiTextScalePercent(int percent)
    {
        var v = Helpers.UiTextScale.ClampPercent(percent);
        if (UiTextScalePercent == v) return;
        UiTextScalePercent = v;
        Helpers.UiTextScale.SetPercent(v);
        Save();
        TextScaleChanged?.Invoke();
    }

    /// <summary>
    /// 设置多行文本的行距倍率并落盘。与 <see cref="SetUiTextScalePercent"/> 同一套路。
    /// </summary>
    public void SetUiLineSpacingPercent(int percent)
    {
        var v = Helpers.UiTextScale.ClampLineSpacing(percent);
        if (UiLineSpacingPercent == v) return;
        UiLineSpacingPercent = v;
        Helpers.UiTextScale.SetLineSpacing(v);
        Save();
        TextScaleChanged?.Invoke();
    }

    /// <summary>
    /// 字号 / 行距变化。窗口订阅它来重算"按行数限高"的那几处。
    /// ★ 与 <see cref="LayoutChanged"/> 分开: 那个是整窗重排(昂贵), 这个只影响文字高度。
    /// </summary>
    public event Action? TextScaleChanged;

    /// <summary>
    /// 设置鼠标滚轮速度百分比并落盘。
    /// ★ 不需要任何广播: 生效值落在 <see cref="Helpers.WheelScroll"/> 的静态字段上,
    ///   下一次滚轮事件直接读到新值, 没有已存在的可视树需要重排。
    /// </summary>
    public void SetWheelSpeedPercent(int percent)
    {
        var v = Helpers.WheelScroll.ClampPercent(percent);
        if (WheelSpeedPercent == v) return;
        WheelSpeedPercent = v;
        Helpers.WheelScroll.SetPercent(v);
        Save();
    }

    /// <summary>
    /// 设置界面字体并落盘, 广播给所有已打开的窗口(见 Helpers.UiFont.Changed)。
    /// 传空串 = 恢复默认。存储值先过清洗: 已卸载的字体/丢失的导入文件回落默认。
    /// ★ 与列数/缩放同理: 生效值落在静态的 UiFont.Current 上, 各窗口各自持有 FontFamily,
    ///   所以必须通知每个窗口重设一次(见 FluentWindow.OnUiFontChanged)。
    /// </summary>
    public void SetUiFont(string? stored)
    {
        var next = Helpers.UiFont.SanitizeStored(stored);
        if (string.Equals(UiFontFamily, next, StringComparison.Ordinal)) return;
        UiFontFamily = next;
        Helpers.UiFont.SetFromSettings(next);
        Save();
    }

    /// <summary>
    /// 影响**布局**的设置变化(列数/缩放)。界面据此重新排版 ——
    /// 与主题那类"换笔刷"不同, 这些必须让可视树重新测量。
    /// </summary>
    public event Action? LayoutChanged;

    /// <summary>
    /// **下载位置**变化。改位置只影响"以后下载到哪", 订阅方(设置页/离线缓存页)要把
    /// 显示的路径换成新值。
    /// ★ 已下载的视频**不迁移**: 那是用户的成品文件, 静默搬动等于替他做决定
    ///   (可能几十 GB, 也可能他就是想留在原处)。
    /// </summary>
    public event Action? DownloadDirChanged;

    /// <summary>
    /// 设置自定义下载位置(空串 = 恢复默认的系统下载文件夹)并落盘, 广播给界面。
    ///
    /// ★ <paramref name="path"/> 先过 AppPaths 校验, 非法/不存在一律回落默认目录 ——
    ///   返回的是**实际生效**的目录, 调用方拿它回显(用户能看到自己填的到底生效没)。
    /// ★ 与旧的 SetCacheRoot 不同: **没有 migrate 参数** —— 下载目录下的文件是成品,
    ///   不该被程序自动搬走。
    /// </summary>
    public string SetDownloadDir(string? path)
    {
        // 归一化后再存: 用户填的 "D:\视频\" 与存着的 "D:\视频" 应当视为同一个。
        var normalized = AppPaths.NormalizeDir(path) ?? "";
        var effective = AppPaths.SetDownloadDir(normalized);
        // ★ 存"生效值"而不是"用户输入": 存了非法路径的话, 下次启动 Normalize 又会把它
        //   判掉回落默认 —— 那等于用户看到的路径和实际用的不是一个。
        //   (还原默认时 effective == DefaultDownloadDir, 存空串以保持"没自定义过"的语义)
        DownloadDir = string.Equals(effective, AppPaths.DefaultDownloadDir, StringComparison.OrdinalIgnoreCase)
            ? ""
            : effective;

        Save();
        DownloadDirChanged?.Invoke();
        return effective;
    }

    /// <summary>
    /// 调节浅色主题亚克力透明度(可调范围见 <see cref="AcrylicOpacityLightMin"/>)并落盘, 广播给所有窗口重设背景
    /// </summary>
    public void SetAcrylicOpacityLight(int opacity)
    {
        opacity = Math.Clamp(opacity, AcrylicOpacityLightMin, AcrylicOpacityLightMax);
        if (AcrylicOpacityLight == opacity) return;
        AcrylicOpacityLight = opacity;
        Save();
        AcrylicChanged?.Invoke();
    }

    /// <summary>调节深色主题亚克力透明度(可调范围见 <see cref="AcrylicOpacityDarkMin"/>)并落盘, 广播给所有窗口重设背景</summary>
    public void SetAcrylicOpacityDark(int opacity)
    {
        opacity = Math.Clamp(opacity, AcrylicOpacityDarkMin, AcrylicOpacityDarkMax);
        if (AcrylicOpacityDark == opacity) return;
        AcrylicOpacityDark = opacity;
        Save();
        AcrylicChanged?.Invoke();
    }


    /// <summary>
    /// 改 CDN 线路设置并落盘。
    /// 三个值放在同一个方法里: 它们总是被同一张设置卡片一起改,
    /// 分开写迟早出现"改了模式却把手动选的那家重置掉"。
    /// </summary>
    public void SetCdn(CdnSelectMode mode, string manualId, bool blockPcdn)
    {
        var nextId = CdnOption.ById(manualId)?.Id ?? "";
        if (CdnMode == mode &&
            string.Equals(CdnManualId, nextId, StringComparison.Ordinal) &&
            BlockPcdn == blockPcdn) return;

        CdnMode = mode;
        CdnManualId = nextId;
        BlockPcdn = blockPcdn;
        Save();
    }

    /// <summary>标记已同意免责声明并落盘(记下同意的是哪一版)</summary>
    public void AcceptDisclaimer()
    {
        if (DisclaimerAccepted) return;
        AcceptedDisclaimerVersion = DisclaimerText.Version;
        // 同步落盘: 这是启动流程里的门, 用户点完可能立刻关闭程序, 不能等后台队列
        SaveNow();
    }

    /// <summary>
    /// 弹幕相关设置被修改后调用: 持久化并广播。
    /// 后两个参数是"可选覆盖": 传 null 表示不改这一项 —— 调用点(播放器滑块/开关)大多
    /// 只关心其中一两个值, 让它们把不关心的项显式传一遍很容易漏掉新加的字段
    /// (表现就是"改 A 顺手把 B 重置回默认")。
    /// </summary>
    public void UpdateDanmakuSettings(bool enabled, int areaPercent, bool smartFilter,
        bool? colorful = null,
        bool? filterScroll = null, bool? filterFixed = null,
        bool? filterColorful = null, bool? filterAdvanced = null,
        int? opacityPercent = null, int? fontScalePercent = null, int? speedLevel = null,
        bool? pillBackground = null, DanmakuTextEffect? textEffect = null)
    {
        var nextColorful = colorful ?? DanmakuColorful;
        var nextFScroll = filterScroll ?? DanmakuFilterScroll;
        var nextFFixed = filterFixed ?? DanmakuFilterFixed;
        var nextFColorful = filterColorful ?? DanmakuFilterColorful;
        var nextFAdvanced = filterAdvanced ?? DanmakuFilterAdvanced;
        // 三个外观项同样走"传 null 表示不改": 播放器调滑杆时只想改不透明度,
        // 要是顺手把字号/速度重置回默认, 用户会觉得"我刚调好的速度又变了"。
        var nextOpacity = Math.Clamp(opacityPercent ?? DanmakuOpacityPercent, 0, 100);
        var nextFont = Math.Clamp(fontScalePercent ?? DanmakuFontScalePercent, 50, 300);
        var nextSpeed = Math.Clamp(speedLevel ?? DanmakuSpeedLevel,
            Helpers.DanmakuMotion.MinSpeedLevel, Helpers.DanmakuMotion.MaxSpeedLevel);
        // 胶囊底衬(2026-11-05): 同样走"传 null 表示不改"。
        var nextPill = pillBackground ?? DanmakuPillBackground;
        // 文字效果: 传 null = 不改; 传进来的值先收拢到合法档位。
        var nextTextEffect = Helpers.DanmakuTextEffects.Normalize(textEffect ?? DanmakuTextEffect);
        var changed = enabled != DanmakuEnabled
            || areaPercent != DanmakuAreaPercent
            || smartFilter != DanmakuSmartFilter
            || nextColorful != DanmakuColorful
            || nextFScroll != DanmakuFilterScroll
            || nextFFixed != DanmakuFilterFixed
            || nextFColorful != DanmakuFilterColorful
            || nextFAdvanced != DanmakuFilterAdvanced
            || nextOpacity != DanmakuOpacityPercent
            || nextFont != DanmakuFontScalePercent
            || nextSpeed != DanmakuSpeedLevel
            || nextPill != DanmakuPillBackground
            || nextTextEffect != DanmakuTextEffect;
        DanmakuEnabled = enabled;
        DanmakuAreaPercent = Math.Clamp(areaPercent, 25, 100);
        DanmakuSmartFilter = smartFilter;
        DanmakuColorful = nextColorful;
        DanmakuFilterScroll = nextFScroll;
        DanmakuFilterFixed = nextFFixed;
        DanmakuFilterColorful = nextFColorful;
        DanmakuFilterAdvanced = nextFAdvanced;
        DanmakuOpacityPercent = nextOpacity;
        DanmakuFontScalePercent = nextFont;
        DanmakuSpeedLevel = nextSpeed;
        DanmakuPillBackground = nextPill;
        DanmakuTextEffect = nextTextEffect;
        Save();
        if (changed) DanmakuSettingsChanged?.Invoke();
    }
}
