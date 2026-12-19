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
    public AppTheme ThemeMode { get; set; } = AppTheme.System;

    /// <summary>播放器浮层(控制栏/弹层/气泡/OSD/小窗栏)配色, 默认跟随应用主题。</summary>
    public PlayerChromeTheme PlayerChromeTheme { get; set; } = PlayerChromeTheme.FollowApp;

    /// <summary>
    /// 图片查看器的配色(2026-12-19, 默认跟随应用主题)。
    /// ★ 老配置缺这个字段 ⇒ 反序列化保留初始化值 FollowApp ⇒ 跟随应用主题。
    /// ★ 与 <see cref="Models.AppSettings.ImageViewerTheme"/> 是读写契约, 两处必须一致。
    /// </summary>
    public ImageViewerTheme ImageViewerTheme { get; set; } = ImageViewerTheme.FollowApp;

    /// <summary>
    /// 窗口背景材质的**可选定值**(设置页那四个胶囊; 顺序就是界面顺序)。
    /// ★ 把"无"放在第一个: 它等价于以前的"亚克力开关关掉", 用户一眼能找到关闭项。
    /// </summary>
    public static readonly BackdropMaterial[] MaterialChoices =
    {
        BackdropMaterial.None, BackdropMaterial.Acrylic, BackdropMaterial.Mica, BackdropMaterial.MicaAlt
    };

    /// <summary>
    /// 当前背景材质(2026-10-06 起是**唯一**的开关+变体选择, 四种平级)。
    /// ★ 是否启用材质 = <c>AcrylicMaterial != None</c>。
    /// </summary>
    public BackdropMaterial AcrylicMaterial { get; set; } = BackdropMaterial.None;

    /// <summary>
    /// 是否启用了背景材质(由材质派生, 不再单独存储)。
    /// ★ 保留它是因为有多处旧调用点读这个语义; 一律由 <see cref="AcrylicMaterial"/> 算出来,
    ///   保证两者**不可能**不一致(以前是两个独立字段, 迟早对不上)。
    /// </summary>
    public bool AcrylicBackground => AcrylicMaterial != BackdropMaterial.None;

    /// <summary>
    /// 亚克力透明度——浅色主题的**可调范围**(用户 2026-10-06 定: 0~50)。
    ///
    /// ★ 语义: 这就是**页面底的不透明度** —— 0% 等于页面底全透(桌面直接透出来, 文字压在壁纸上),
    ///   50% 等于一半实色。数值越小越透、亚克力感越强。
    /// ★ 为什么两端不做成 0~100: 上限 100% 时页面底完全不透明, 亚克力一点都看不见,
    ///   等于白开了这个开关; 所以上限收到 50, 保证"在任何可调位置都看得出亚克力"。
    /// ★★★ **下限 0 是这个设计的核心**(2026-10-17 回归教训, 别再改):
    ///   "亚克力"这个材质的**全部意义就是半透明**。上一轮我为了修"发脏",
    ///   在 ApplyAcrylicSurfaces 里给亚克力加了一个"不透明度下限 0.70" ——
    ///   结果亚克力直接变成不透明材质, 用户当场反馈"亚克力现在不透明了"。
    ///   ⇒ **绝对不要**在这里面再加任何下限/上限/映射把用户的选择往中间拉:
    ///     滑杆给多少, 页面底就该是多少(双叠由 ThemeService.ToOverlayAlpha 反解)。
    ///     "发闷/显脏"要用**颜色**解决(把灰换成白), 不能用"提高不透明度"解决。
    /// ★ 范围只写在这里一处: Load 的兜底、setter 的夹取、设置页滑杆的上下限、默认值
    ///   **全部**引用它, 免得以后有人只改一处(会出现"滑杆能拉但存不进去", 或默认值落在范围外
    ///   导致滑杆被顶死在端点)。
    /// </summary>
    public const int AcrylicOpacityLightMin = 0;
    /// <inheritdoc cref="AcrylicOpacityLightMin"/>
    public const int AcrylicOpacityLightMax = 50;

    /// <summary>
    /// 亚克力透明度——深色主题的可调范围(30~70)。整体比浅色高一档:
    /// 深色底本来就暗, 压太低会和壁纸糊在一起、分不出层次。
    /// </summary>
    public const int AcrylicOpacityDarkMin = 30;
    /// <inheritdoc cref="AcrylicOpacityDarkMin"/>
    public const int AcrylicOpacityDarkMax = 70;

    /// <summary>
    /// 亚克力背景透明度——浅色主题(默认 30, 可调 0~50)。数值越小越透明, 越大越不透明。
    /// 只影响"页面底/侧边栏"这两层的透明度, 不影响卡片/浮层等实色块。
    /// ★ 默认 30 是历史沿用值: 亚克力这套最早写死的就是 0x4D(≈30%), 观感验证过。
    /// </summary>
    public int AcrylicOpacityLight { get; set; } = 30;

    /// <summary>
    /// 亚克力背景透明度——深色主题(默认 50, 可调 30~70)。深色主题取区间中值:
    /// 深色底不透明度给太低会整片发糊, 给太高又会盖掉壁纸的层次。
    /// </summary>
    public int AcrylicOpacityDark { get; set; } = 50;

    /// <summary>
    /// 卡片页每行显示几列(0 = 自动, 按窗口宽度算)。
    ///
    /// ★ 为什么要给用户定死列数的能力: 自动列数是"按宽度尽量塞", 在宽屏上会一直加到 6~8 列、
    ///   每张卡很小; 用户可能就想固定 4 列。所以给一个"我就要 N 列"的选项(0 保持原有自动行为)。
    /// ★ 范围与夹取见 <see cref="Helpers.CardWall.FixedColumnsMin"/> —— 只写在那里一处。
    /// </summary>
    public int CardColumns { get; set; }

    /// <summary>
    /// 「动态」页右栏的排版(2026-10-15 新增): false = 动态卡(单列, 头像+发布时间+视频),
    /// true = 卡片墙(多列网格)。默认动态卡, 见 AppSettings 的同名属性。
    ///
    /// ★ 这是**用户偏好**: 点一次切换就记住, 重启/切页回来还是他选的那档 ——
    ///   与"卡片列数"同一类(改了立刻落盘, 不跟着片源/页面走)。
    /// </summary>
    public bool FollowCardWall { get; set; }

    /// <summary>
    /// 软件缩放百分比(默认 100 = 不缩放)。范围见 <see cref="Helpers.UiScale.MinPercent"/>。
    ///
    /// ★ 与"系统 DPI 缩放"是两件事: 那个由 Windows 管、作用于所有程序;
    ///   这个是本程序自己按百分比缩放界面(给"系统 125% 但还想再大一点"这类需求用)。
    /// </summary>
    public int UiScalePercent { get; set; } = 100;

    /// <summary>
    /// 界面**文字**缩放百分比(默认 110)。只放大字号与行距, 控件/间距/图片不动。
    /// 范围/默认值见 <see cref="Helpers.UiTextScale"/> —— 只写在那里一处。
    ///
    /// ★ 与上面的 <see cref="UiScalePercent"/> 是**两件事**, 别合并:
    ///   那个是整窗按比例放大(LayoutTransform, 字与控件一起变), 这个只动文字。
    ///   用户抱怨"字小"时真正要的是这个 —— 整窗放大会把一屏的条目数一起减掉。
    /// ★ 与 Models/AppSettings.UiTextScalePercent 是**读写契约**, 两处必须一致。
    /// </summary>
    public int UiTextScalePercent { get; set; } = Helpers.UiTextScale.DefaultPercent;

    /// <summary>
    /// 多行文本的行距倍率(默认 100)。与字号缩放共用同一本令牌字典, 但独立可调。
    /// ★ 与 Models/AppSettings.UiLineSpacingPercent 是**读写契约**, 两处必须一致。
    /// </summary>
    public int UiLineSpacingPercent { get; set; } = Helpers.UiTextScale.DefaultLineSpacing;

    /// <summary>
    /// 鼠标滚轮速度百分比(默认 250 = 系统默认每格距离的 2.5 倍, 100 = 与原生相同)。
    /// 范围/默认值见 <see cref="Helpers.WheelScroll"/> —— 只写在那里一处。
    ///
    /// ★ 与"条目滚动"无关: 虚拟化列表按条滚, 保持引擎原生(见 Helpers/Ui/WheelScroll 的说明)。
    /// ★ 它不是"改个资源"那种轻量变更: 生效值落在 WheelScroll 的静态字段上,
    ///   滚轮事件里直接读, 所以这里只需要同步一次 + 落盘。
    /// </summary>
    public int WheelSpeedPercent { get; set; } = Helpers.WheelScroll.DefaultPercent;

    /// <summary>
    /// **自定义下载/缓存位置**(空串 = 用默认的系统「下载」文件夹)。
    /// 下载的视频与"图片另存为"都存到这里(见 <see cref="AppPaths.DownloadDir"/>)。
    /// ★ 2026-10-11 由 <c>CacheRoot</c> 改名而来, 语义从"内部缓存根"改成"下载目录"
    ///   —— 用户理解的"缓存位置"就是"下载的视频存哪"(见 AppPaths.DownloadDir 的说明)。
    /// ★ 内部缓存(imgcache/vcache)不再暴露, 固定在 <see cref="AppPaths.DataDir"/>。
    /// ★ 读取时一律过 <see cref="AppPaths.NormalizeDir"/> 校验: 目录不存在/非法路径
    ///   就让下载回落默认目录, 而不是把脏路径带到下游去抛异常。
    /// </summary>
    public string DownloadDir { get; set; } = "";

    /// <summary>
    /// 下载时是否随包保存弹幕(默认开)。与 <see cref="Models.AppSettings.DownloadSaveDanmaku"/>
    /// 是读写契约; 下载窗的勾选默认值来自这里。
    /// </summary>
    public bool DownloadSaveDanmaku { get; set; } = true;

    /// <summary>下载时是否随包保存字幕(默认开)。</summary>
    public bool DownloadSaveSubtitles { get; set; } = true;

    /// <summary>下载保存格式: 0 = 合并 MP4(默认), 1 = 音视频分轨。</summary>
    public DownloadOutput DownloadOutput { get; set; } = DownloadOutput.MuxedMp4;

    /// <summary>弹幕开关(全局)</summary>
    public bool DanmakuEnabled { get; set; } = true;

    /// <summary>弹幕显示区域占比(25~100)</summary>
    public int DanmakuAreaPercent { get; set; } = 25;

    /// <summary>弹幕智能屏蔽</summary>
    public bool DanmakuSmartFilter { get; set; } = true;

    /// <summary>彩色弹幕(关掉则统一白色)</summary>
    public bool DanmakuColorful { get; set; } = true;

    /// <summary>
    /// 弹幕关键词屏蔽 —— **2026-11-05 已删除**。
    ///
    /// ★ 字段本身**保留在存储层**(不再读取/写入)是为了老配置不报错: settings.json 里
    ///   还留着这条, 反序列化时多一个字段不会出错, 直接忽略即可。
    ///   真正删掉的是"生效链路"(设置项 + 播放器过滤分支 + 解析器)。
    /// </summary>

    /// <summary>
    /// 弹幕类型过滤: 只显示勾选的类型(滚动/固定/彩色/高级)。
    ///
    /// ★ 为什么用"四个 bool"而不是一个位标志/枚举串:
    ///   · 界面上就是四个独立开关(截图里的胶囊按钮), 位运算每次都要拆合, 容易写错;
    ///   · 存 JSON 时 bool 可读、老配置缺字段自动拿默认值, 不需要版本兼容代码;
    ///   · 与 DanmakuColorful 那种"单项开关"语义一致 —— 新增一类只要加一个 bool。
    /// ★ 默认全部显示(true): 过滤是"减法"功能, 默认不该动用户能看到的弹幕。
    /// </summary>
    public bool DanmakuFilterScroll { get; set; } = true;

    /// <summary>固定弹幕(顶部/底部)</summary>
    public bool DanmakuFilterFixed { get; set; } = true;

    /// <summary>彩色弹幕(与"彩色弹幕"显示开关不同: 这里是从过滤角度决定"要不要放行")</summary>
    public bool DanmakuFilterColorful { get; set; } = true;

    /// <summary>高级弹幕(mode 7 高级 / 8 代码 / 9 BAS)</summary>
    public bool DanmakuFilterAdvanced { get; set; } = true;

    /// <summary>弹幕不透明度(20~100)。★ 缺这条时白字压在亮画面上完全看不见</summary>
    public int DanmakuOpacityPercent { get; set; } = 80;

    /// <summary>弹幕字号(缩放百分比, 50~300)。★ 与泳道高联动, 见 DanmakuLaneRatio</summary>
    public int DanmakuFontScalePercent { get; set; } = 100;

    /// <summary>
    /// 弹幕速度档位(0 最慢 ~ 4 最快)。
    ///
    /// ★ 为什么用**整数档位**而不是"倍数/百分比":
    ///   B 站客户端也是档位(慢/较快/适中/快/极快), 而弹幕的横穿时长直接决定
    ///   同一条泳道能不能塞下两条(见 AllocateRollingLane 的追尾校验)。
    ///   存成百分比看着更"精确", 但换算出来的秒数会出现 7.7s 这种值,
    ///   滑杆每动一格观感几乎不变, 用户只会觉得"滑块失灵"。
    ///   整数档 → 一一对应的秒数, 改动幅度看得见。
    /// 升序: 档位越大越快。
    /// </summary>
    public int DanmakuSpeedLevel { get; set; } = 2;

    /// <summary>
    /// 弹幕是否带**半透明圆角胶囊底衬**(2026-11-05 新增)。
    ///
    /// ★ 背景: 2026-10-07 用户要求去掉弹幕的长方形底衬(纯文字更清爽), 底衬被整个删掉。
    ///   但纯白字压在明亮画面上会看不清 —— 这次把它作为**可选项**加回来, 默认开。
    /// ★ 与 AppSettings.DanmakuPillBackground 是**读写契约**, 两处必须一致。
    /// ★ 老配置缺这个字段 → 反序列化保持属性初始化值 → 自动落到默认(开), 不需要版本兼容。
    /// </summary>
    /// ★ 2026-12-14 用户定稿默认配置: **关**(默认改用「重墨」描边, 不再垫胶囊)。
    public bool DanmakuPillBackground { get; set; } = false;

    /// <summary>
    /// 弹幕文字的墨色效果(重墨 / 描边 / 45°投影 / 关)。
    ///
    /// ★ 默认「描边」: 初始化值引用 DanmakuTextEffects.Default ⇒ 老配置缺字段时反序列化
    ///   保留初始化值, 自动落到默认, 不需要版本兼容代码。
    /// ★ 与 AppSettings.DanmakuTextEffect 是**读写契约**, 两处必须一致。
    /// </summary>
    public DanmakuTextEffect DanmakuTextEffect { get; set; } = DanmakuTextEffects.Default;

    // ------------------------------------------------------------ 列表屏蔽(FilterService)

    /// <summary>按标题屏蔽的关键词(包含匹配, 空格/逗号分隔)。与 AppSettings 同名属性是读写契约。</summary>
    public string FilterTitleKeyword { get; set; } = "";

    /// <summary>按 UP 主屏蔽的关键词(包含匹配)。与 AppSettings 同名属性是读写契约。</summary>
    public string FilterUpKeyword { get; set; } = "";

    /// <summary>一键屏蔽的 UP 主(精确同名 + UID)。与 AppSettings 同名属性是读写契约。</summary>
    public List<BlockedUpEntry> FilterBlockedUps { get; set; } = new();

    /// <summary>一键屏蔽的标题(完全相同才命中)。与 AppSettings 同名属性是读写契约。</summary>
    public List<string> FilterBlockedTitles { get; set; } = new();

    /// <summary>
    /// 默认画质(qn)。用户在设置页**开始播放前**预先选定的清晰度,
    /// 之后每次点开视频/换集都用它起播; 该档不可用时自动降级(见 ApiClient.GetPlayUrlAsync)。
    /// ★ 默认取 <see cref="QualityPreference.DefaultQn"/>(1080P) —— 与新增本设置项之前
    ///   播放器里写死的 qn=80 一致, 老用户升级后起播画质不变。
    /// 老配置没有这个字段 → 反序列化保持属性初始化值 → 自动落到默认档。
    /// </summary>
    public int PreferredQualityQn { get; set; } = QualityPreference.DefaultQn;

    /// <summary>
    /// 首页「推荐」用哪套算法: 网页版(wbi/index/top/feed/rcmd) 或
    /// App 端(app.bilibili.com/x/v2/feed/index)。
    ///
    /// ★ 默认网页版: App 端接口按历史实测对第三方客户端可能返回更通用的内容,
    ///   保持 Web 为默认不会让老用户升级后突然换一套推荐池。用户可在设置页切换。
    /// </summary>
    public RecommendSource RecommendSource { get; set; } = RecommendSource.Web;

    /// <summary>
    /// 主题色(强调色)的 `#RRGGBB`。空 = 用默认的 B 站粉。
    /// 老配置没有这个字段 → 反序列化保持初始化值(空串) → 自动落到默认色。
    /// </summary>
    public string AccentColor { get; set; } = "";

    /// <summary>
    /// 界面字体(2026-11-14 新增)。存储语义(单字段 + 哨兵):
    /// 空串 = 默认字体栈; 普通字体名 = 系统已安装字体; "file:目录名" = 导入的字体文件。
    /// 详见 Helpers.UiFont 的类注释。
    /// ★ 与 <see cref="Models.AppSettings.UiFontFamily"/> 是读写契约, 两处必须一致。
    /// 老配置没有这个字段 → 反序列化保持初始化值(空串) → 自动落到默认字体。
    /// </summary>
    public string UiFontFamily { get; set; } = "";

    /// <summary>
    /// 快捷键覆盖项(2026-11-28 新增): 操作 id → 规范组合键; 空串 = 主动清空绑定。
    /// 未出现的 id = 使用 ShortcutCatalog 的默认键。
    /// ★ 读盘时由 <see cref="Helpers.ShortcutMap.Build"/> 清洗(未知 id / 非法键 /
    ///   系统保留组合 / 冲突项一律丢弃), 所以这里的键值永远是"能直接拿去匹配"的。
    /// ★ 与 <see cref="Models.AppSettings.Shortcuts"/> 是读写契约, 两处必须一致。
    /// </summary>
    public Dictionary<string, string> Shortcuts { get; set; } = new();

    /// <summary>关闭主窗口时是否最小化到托盘。
    ///
    /// 默认 **true**: 点右上角关闭键只是把窗口收进托盘(进程继续跑, 双击托盘图标恢复),
    /// 要真正退出得走托盘右键菜单的「退出」。这是用户在 2026-09-24 明确要求的行为 ——
    /// 但必须给一个关掉的入口: 有一部分用户不接受"点了关闭程序还在后台跑"。
    /// </summary>
    public bool CloseToTray { get; set; } = true;

    /// <summary>
    /// 用户**已看过**设置向导的标记(空串 = 从没看过, 非空 = 看过)。
    ///
    /// ★ 不再存版本号: 只记"看过没有", 与版本无关(任意版本都用同一个向导)。
    /// ★ 落盘键名仍是历史字段名 <c>OnboardingSeenVersion</c>(见 Models.AppSettings.OnboardingSeen 上的
    ///   JsonPropertyName)—— 老配置里的版本号字符串读进来仍然非空, 等价于"看过", 不需要迁移。
    /// ★ 与 <see cref="Models.AppSettings.OnboardingSeen"/> 是读写契约, 两处必须一致。
    /// </summary>
    public string OnboardingSeen { get; set; } = "";

    /// <summary>
    /// 是否需要弹设置向导: 没看过就弹, 看过就不再弹(不看版本号, 见 OnboardingCatalog.IsDue)。
    /// </summary>
    public bool NeedsOnboarding => Models.OnboardingCatalog.IsDue(OnboardingSeen);

    /// <summary>标记已看过并同步落盘(关掉向导 = 完成, 点 × / Esc / 末页按钮都走这里)。</summary>
    public void MarkOnboardingSeen()
    {
        if (!NeedsOnboarding) return;
        OnboardingSeen = Models.OnboardingCatalog.SeenMarker;
        // ★ 同步落盘: 向导随时会被关掉, 异步写盘排在"下次启动之后"就等于没写。
        SaveNow();
    }

    /// <summary>
    /// 点击正文里的链接时用系统默认浏览器打开。
    ///
    /// 默认 **false**(用应用内置浏览器): 内置 WebView2 共用登录态, 打开 B 站页面不用再登录。
    /// 但有些用户更想要系统浏览器(插件 / 下载 / 密码管理都在那边), 所以给一个开关。
    /// 只影响 <see cref="LinkLauncher.OpenWebBrowser"/> 的入口; 内置浏览器里的
    /// ★ 2026-12-13 起 B 站视频 / 番剧 / 直播链接**不经过这个开关**: 它们由
    ///   <see cref="BiliMediaRouter"/> 直接在应用内播放(见 <see cref="LinkLauncher.OpenInBrowser"/>)。
    /// "在浏览器中打开"按钮始终走系统浏览器, 不受它影响。
    /// ★ 与 <see cref="Models.AppSettings.OpenLinksInExternalBrowser"/> 是读写契约。
    /// </summary>
    public bool OpenLinksInExternalBrowser { get; set; }

    /// <summary>启动后自动检查更新(默认关; 打开后可在设置页手动检查)</summary>
    public bool AutoCheckUpdate { get; set; }

    /// <summary>解析后的生效镜像前缀(空 = 直连); 由开关+预设+自定义地址算出</summary>
    public string UpdateMirror { get; set; } = "";

    /// <summary>是否启用更新镜像(默认 false = 直连 GitHub)</summary>
    public bool UpdateMirrorEnabled { get; set; }

    /// <summary>镜像预设: gh-proxy / 自定义（ghfast、ghproxy 实测不可用, 2026-11-29 移除）</summary>
    public string UpdateMirrorPreset { get; set; } = "gh-proxy";

    /// <summary>自定义镜像地址(仅预设=自定义时生效)</summary>
    public string UpdateMirrorCustom { get; set; } = "";

    /// <summary>用户点过「跳过此版本」的版本号(空 = 没跳过; 只影响自动检查, 见 UpdateChecker.AutoCheckAsync)</summary>
    public string SkippedVersion { get; set; } = "";

    /// <summary>
    /// 上一次「自动检查更新失败」提示窗弹出的时间(UTC); 空 = 从未提示过。
    /// 只用于失败提示的 24 小时节流(见 Helpers.UpdateFailurePolicy), 不影响其它逻辑。
    /// ★ 与 Models/AppSettings 的同名属性是读写契约。
    /// </summary>
    public DateTimeOffset? LastUpdateFailureNoticeUtc { get; set; }

    /// <summary>
    /// 免登录 1080P(默认开)。未登录时给取流请求补 try_look + dm_img_* 四件套,
    /// 把匿名可见清晰度从 360P/480P 提到 720P/1080P —— 依据见 ApiClient.ApplyTryLook。
    /// </summary>
    public bool NoLogin1080P { get; set; } = true;

    /// <summary>
    /// 是否开启**崩溃转储**(2026-11-28 新增, 默认**开**)。
    ///
    /// ★ 为什么需要它: 用户报的"窗口冻住 → 进程消失"是原生层崩溃(典型是 libmpv 里的
    ///   0xc0000005), 那不是 .NET 异常, 我们的兜底处理器一次都不会跑 ——
    ///   errors.txt 里一个字都没有, 事件查看器也只有一句"应用程序错误"。
    ///   开了转储, 原生崩溃时会写出一个 minidump, 拿到它就能直接看到崩在哪条原生调用上
    ///   (见 <see cref="CrashDumpService"/>)。
    ///
    /// ★ 默认**关**: VEH 在 first-chance 异常里同步写 dump 会挂起触发线程, 可能把
    ///   原本可恢复的 WPF/WebView2 原生异常放大成 CoreCLR fatal error。安装器登记的
    ///   WER LocalDumps 仍可在进程外生成转储, 不干扰运行。
    /// ★ 这个开关是"用户意图"的记录; 真正落地要装上进程内的异常处理器
    ///   (见 <see cref="ApplyCrashDumpSetting"/>)。
    /// ★ 与 <see cref="Models.AppSettings.CrashDumpEnabled"/> 是读写契约。
    /// </summary>
    public bool CrashDumpEnabled { get; set; }

    // ----------------- CDN(线路)设置 -----------------
    // 详见 Models/CdnOption.cs 与 Services/CdnService.cs

    /// <summary>
    /// 线路选择策略(默认跟随服务端)。
    /// ★ 2026-11-21: "自动测速"已删除, 只剩 跟随服务端 / 手动指定。
    ///   旧配置里的 Auto 由 <see cref="ApplySanitized"/> 归一成 ServerDefault。
    /// </summary>
    public CdnSelectMode CdnMode { get; set; } = CdnSelectMode.ServerDefault;

    /// <summary>手动模式下选定的 CDN Id(见 CdnOption.All; 空/失效时退回跟随服务端)</summary>
    public string CdnManualId { get; set; } = "";

    /// <summary>
    /// 屏蔽 PCDN(点对点分发)。默认**开** —— PCDN 拿其他用户的带宽做节点,
    /// 速度不稳定且对他人有影响; 实测同一档清晰度常规 CDN 吞吐高一倍以上。
    /// </summary>
    public bool BlockPcdn { get; set; } = true;

    /// <summary>用户同意过的是第几版声明(见 DisclaimerText.Version)</summary>
    public int AcceptedDisclaimerVersion { get; set; }

    /// <summary>
    /// 播放器音量(0~100), 跨视频继承 —— 调一次, 之后打开的每个视频都是这个音量。
    ///
    /// ★ 为什么不做"关窗即还原成 80": 用户的音量偏好是**长期**的(有人常年 30%, 有人常年
    ///   满格), 每个视频都要重调一遍纯属折腾。0 也照样存 —— 那是用户主动静音的,
    ///   下次打开还该是静音(与"静音键"的语义一致)。
    /// ★ 与 <see cref="Models.AppSettings.PlayerVolume"/> 是读写契约, 两处必须一致。
    /// </summary>
    public int PlayerVolume { get; set; } = 80;

    /// <summary>
    /// 上次长按倍速(鼠标长按视频区 / 长按快进键)用到的档位(2026-11-28, issue #131)。
    ///
    /// ★ 与 <see cref="Models.AppSettings.FastForwardRate"/> 是读写契约, 两处必须一致。
    /// ★ 只可能是 1.5 / 2 / 3 三档之一: 写入走 <see cref="SetFastForwardRate"/>
    ///   (先 Normalize 再存), 读取由 ApplySanitized 过 FastForwardSpeedPolicy.Normalize。
    ///   手改配置写成 2.5 也不会流进播放器, 否则 OSD 的三个档位胶囊会一个都不亮。
    /// </summary>
    public float FastForwardRate { get; set; } = Helpers.FastForwardSpeedPolicy.Default;

    /// <summary>
    /// 优先高音质音轨(默认开)。开启后取流请求带 fnval=4048,
    /// 有 Hi-Res 无损 / 杜比音轨时优先选它们; 普通视频仍回落到 192K AAC。
    /// 与 <see cref="Models.AppSettings.PreferHighQualityAudio"/> 是读写契约。
    /// </summary>
    public bool PreferHighQualityAudio { get; set; } = true;

    /// <summary>
    /// 播放器音质档位(2026-11-06, 控制栏音质按钮)。
    /// 与 <see cref="Models.AppSettings.PreferredAudioTier"/> 是读写契约。
    /// </summary>
    public AudioTier PreferredAudioTier { get; set; } = AudioTier.Auto;

    /// <summary>
    /// 下次打开视频时自动跳到此前的观看进度(默认开)。
    /// 关闭后仍然记录进度, 只是不自动跳转 —— 给"想从头再看一遍"的用户留一个入口。
    /// </summary>
    public bool AutoResume { get; set; } = true;

    /// <summary>
    /// 打开新视频时先显示评论(默认关, 仍从简介页进入)。
    /// 播放器在换稿件时读取; 同一稿件切分P不重套默认标签(见 PlayerWindow.Loading 的 _infoTabBvid)。
    /// </summary>
    public bool OpenVideoOnComments { get; set; }

    /// <summary>发表评论/回复成功后是否保存到本机「评论记录」(默认开)。</summary>
    public bool SaveReply { get; set; } = true;

    /// <summary>无痕模式是否保存为永久 (默认关)。退出无痕时一起清掉。</summary>
    public bool IncognitoPermanent { get; set; }

    /// <summary>
    /// 是否在播放器信息栏显示「相关视频」(默认开)。
    ///
    /// ★ 关闭后: 播放器不请求 /x/web-interface/archive/related, 信息栏也不显示那一块。
    ///   相关视频是后台补充信息, 关掉不影响正在播放的视频本身。
    /// ★ 老配置缺这个字段 ⇒ 反序列化保留属性初始化值 true ⇒ 行为与改动前一致。
    /// ★ 与 <see cref="Models.AppSettings.ShowRelatedVideos"/> 是读写契约。
    /// </summary>
    public bool ShowRelatedVideos { get; set; } = true;

    /// <summary>
    /// 骨架屏占位动效档位(默认跟随系统)。
    ///
    /// ★ FollowSystem 读的是 <c>SystemParameters.ClientAreaAnimation</c>, 与项目里
    ///   已有的系统动效判据一致(见 ImagePreviewWindow.AnimateSlideAsync)。
    /// ★ 老配置缺这个字段 ⇒ 反序列化保留 FollowSystem ⇒ 与新增本设置项之前一致。
    /// ★ 与 <see cref="Models.AppSettings.SkeletonMotionMode"/> 是读写契约。
    /// </summary>
    public SkeletonMotionMode SkeletonMotionMode { get; set; } = SkeletonMotionMode.FollowSystem;

    /// <summary>
    /// 播放器右侧详情栏左缘那条「展开/收起」把手是否显示(默认**开**)。
    ///
    /// ★ 关掉之后那条 14×88 的窄条不再出现(详情栏仍是常规的 400 宽),
    ///   给"从来不展开详情栏"的用户一个干净的右栏。
    /// ★ 关闭只影响**入口**: 已经处于展开态的窗口保持原状, 由 Esc 或重新打开开关处理 ——
    ///   否则用户会在"展开态 + 把手消失"的情况下找不到出口。
    /// ★ 老配置缺这个字段 ⇒ 反序列化保留属性初始化值 true ⇒ 行为与改动前一致。
    /// ★ 与 <see cref="Models.AppSettings.ShowInfoExpandGrip"/> 是读写契约。
    /// </summary>
    public bool ShowInfoExpandGrip { get; set; } = true;

    /// <summary>
    /// 点楼中楼预览框时直接打开评论卡片(默认**关**)。
    /// ★ 行为在点击那一刻读本属性, 无需广播事件(改完立即生效)。
    /// ★ 与 <see cref="Models.AppSettings.ThreadClickOpensCard"/> 是读写契约。
    /// </summary>
    public bool ThreadClickOpensCard { get; set; }

    /// <summary>
    /// 自动连播(2026-11-19 新增, 默认**开**)。
    ///
    /// ★ 播完后自动播下一条: 多P 视频先接下一个 P, 再接合集/番剧的下一集,
    ///   都没有才接「相关视频」列表。
    ///   换片前有 5 秒倒计时, 随时可取消(见 Helpers/AutoPlayPolicy)。
    /// ★ 关闭相关视频显示时, 播放器**仍然**会取一次相关视频 —— 那是连播的固定队列,
    ///   只是不往信息栏里显示。所以"关掉推荐"与"关掉连播"是两件事。
    /// ★ 老配置缺这个字段 ⇒ 反序列化保留初始化值 true ⇒ 与"默认开启"一致。
    /// ★ 与 <see cref="Models.AppSettings.AutoPlayNext"/> 是读写契约。
    /// </summary>
    public bool AutoPlayNext { get; set; } = true;

    /// <summary>
    /// 字幕: 有字幕的视频自动显示(默认**关** —— 字幕是"有人要"的增强功能, 默认开会对
    /// "只看画面"的用户多一层遮挡; 想要的用户在播放器点一次 CC 就记住了)。
    /// ★ 老配置缺这个字段 ⇒ false ⇒ 与"从未开启"一致, 不需要版本兼容。
    /// ★ 与 <see cref="Models.AppSettings.SubtitleEnabled"/> 是读写契约。
    /// </summary>
    public bool SubtitleEnabled { get; set; }

    /// <summary>字幕语言偏好(lan 代码)。空串 = 还没选过, 自动选轨走 PickPreferred 的默认序。</summary>
    /// <summary>★ 与 <see cref="Models.AppSettings.SubtitleLan"/> 是读写契约。</summary>
    public string SubtitleLan { get; set; } = "";

    /// <summary>字幕字号(缩放百分比, 80~160)。默认 100。★ 与 <see cref="Models.AppSettings.SubtitleFontPercent"/> 是读写契约。</summary>
    public int SubtitleFontPercent { get; set; } = 100;

    /// <summary>字幕字号的合法下限(与播放器弹层滑杆的 Minimum 保持一致, 别各写一个)</summary>
    public const int SubtitleFontMinPercent = 80;

    /// <summary>字幕字号的合法上限</summary>
    public const int SubtitleFontMaxPercent = 160;

    /// <summary>
    /// 是否记住播放器窗口大小**和位置**(默认开)。
    ///
    /// ★ 关掉后: 播放器每次打开都用 XAML 里的默认 1280×760 并按 CenterScreen 居中,
    ///   也不再写盘 —— 给"不想让窗口被上次操作影响"的用户一个干净入口(多显示器/演示场景常见)。
    /// ★ 位置记忆(2026-11-07 新增)与大小共用这一个开关: 用户的心智是同一件事 ——
    ///   "我摆好的窗口, 下次打开还是那样", 大小归大小、位置归位置拆成两个开关反而难解释。
    /// ★ 会记住**常规最大化**状态(2026-12-01): "最大化后直接关掉、下次还是最大化" 是用户的
    ///   合理预期(此前重开总会退回常规窗口, 用户报为"最大化后窗口大小没记住")。但全屏(F)/
    ///   铺满窗口/小窗/详情栏展开这些**播放模式**仍不记 —— 它们是临时观看态, 不该带到下次。
    /// </summary>
    public bool RememberPlayerWindowSize { get; set; } = true;

    /// <summary>上一次播放器窗口的宽度(DIP; 0 = 还没记过, 用 XAML 默认值)</summary>
    public int PlayerWindowWidth { get; set; }

    /// <summary>上一次播放器窗口的高度(DIP; 0 = 还没记过, 用 XAML 默认值)</summary>
    public int PlayerWindowHeight { get; set; }

    /// <summary>
    /// 上一次播放器窗口左上角的 X(DIP; null = 还没记过, 保持 CenterScreen 居中)。
    /// ★ 用可空而不是 0 哨兵: (0,0) 本身是合法坐标(多屏布局里常见), 必须能区分"没记过"。
    /// </summary>
    public int? PlayerWindowLeft { get; set; }

    /// <summary>上一次播放器窗口左上角的 Y(DIP; null = 还没记过, 保持 CenterScreen 居中)</summary>
    public int? PlayerWindowTop { get; set; }

    /// <summary>
    /// 上次关闭播放器时窗口是否处于**常规最大化**状态(2026-12-01 新增, 默认 false)。
    /// ★ 只记常规最大化; 全屏/铺满窗口/小窗/详情栏展开不算(那些是临时观看态)。
    /// ★ 与 <see cref="RememberPlayerWindowSize"/> 共用开关: 关掉窗口记忆时既不读也不写。
    /// ★ 与 <see cref="Models.AppSettings.PlayerWindowMaximized"/> 是读写契约。
    /// </summary>
    public bool PlayerWindowMaximized { get; set; }

    // ------------------------------------------------------------ 主界面窗口几何(issue #98)

    /// <summary>
    /// 是否记住**主界面**窗口大小与位置(2026-11-20, issue #98; 默认开)。
    /// ★ 与播放器的开关**独立**: 用户可能只想让播放器记忆、主界面固定, 反之亦然;
    ///   合并成一个开关会让"我只想改播放器"变成两边一起变。
    /// ★ 同样不记最大化状态: 那是临时态, 不该带到下一次启动。
    /// </summary>
    public bool RememberMainWindowPlacement { get; set; } = true;

    /// <summary>上一次主界面窗口的宽度(DIP; 0 = 还没记过, 用 XAML 默认值)</summary>
    public int MainWindowWidth { get; set; }

    /// <summary>上一次主界面窗口的高度(DIP; 0 = 还没记过, 用 XAML 默认值)</summary>
    public int MainWindowHeight { get; set; }

    /// <summary>上一次主界面窗口左上角的 X(DIP; null = 还没记过, 保持 CenterScreen 居中)。契约同 <see cref="PlayerWindowLeft"/>。</summary>
    public int? MainWindowLeft { get; set; }

    /// <summary>上一次主界面窗口左上角的 Y(DIP; null = 还没记过, 保持 CenterScreen 居中)</summary>
    public int? MainWindowTop { get; set; }

    // ------------------------------------------------------------ 图片查看器窗口几何

    /// <summary>
    /// 上一次图片查看器窗口的宽度(DIP; 0 = 还没记过, 用 XAML 默认 1120)。
    /// ★ 与 <see cref="Models.AppSettings.ImageViewerWindowWidth"/> 是读写契约。
    /// </summary>
    public int ImageViewerWindowWidth { get; set; }

    /// <summary>上一次图片查看器窗口的高度(DIP; 0 = 还没记过, 用 XAML 默认 760)。契约同上。</summary>
    public int ImageViewerWindowHeight { get; set; }

    /// <summary>上一次图片查看器窗口左上角的 X(DIP; null = 还没记过, 保持 CenterOwner 居中)。契约同 <see cref="PlayerWindowLeft"/>。</summary>
    public int? ImageViewerWindowLeft { get; set; }

    /// <summary>上一次图片查看器窗口左上角的 Y(DIP; null = 还没记过, 保持居中)</summary>
    public int? ImageViewerWindowTop { get; set; }

    /// <summary>
    /// 上次关闭图片查看器时窗口是否处于最大化(默认 false)。
    /// ★ 与几何分开存: 尺寸与状态是两次独立判断, 合并会让"尺寸没变"吞掉状态变化
    ///   (与 <see cref="PlayerWindowMaximized"/> 同一套理由)。
    /// ★ 与 <see cref="Models.AppSettings.ImageViewerWindowMaximized"/> 是读写契约。
    /// </summary>
    public bool ImageViewerWindowMaximized { get; set; }

    // ------------------------------------------------------------ 鼠标侧键翻页

    /// <summary>
    /// 鼠标侧键是否用于「返回上一页 / 前进下一页」(默认开)。
    /// ★ 与 <see cref="Models.AppSettings.SideKeyNavigationEnabled"/> 是读写契约。
    /// </summary>
    public bool SideKeyNavigationEnabled { get; set; } = true;

    /// <summary>
    /// 「返回上一页」绑定的鼠标键 token(默认 XButton1)。
    /// ★ 与 <see cref="Models.AppSettings.SideKeyBackButton"/> 是读写契约。
    /// </summary>
    public string SideKeyBackButton { get; set; } = SideKeyNavigationPolicy.DefaultBackToken;

    /// <summary>
    /// 「前进下一页」绑定的鼠标键 token(默认 XButton2)。
    /// ★ 与 <see cref="Models.AppSettings.SideKeyForwardButton"/> 是读写契约。
    /// </summary>
    public string SideKeyForwardButton { get; set; } = SideKeyNavigationPolicy.DefaultForwardToken;
}
