# 变更记录

本文件记录 `mpv-core` 分支（VLC → libmpv 迁移线）相对上游 `main` 的关键变更。
按主题组织而不是按 commit 罗列——重点写**为什么改**，因为这些都是踩过坑之后的结论。
逐条 commit 历史见 `git log`。

## 1.9.8 · 2026-12-20

本轮是**播放内核架构重构**：把状态真源搬到 libmpv 的观察属性上，删掉在 mpv 上
永远不成立的画面冻结自愈链路，并补上音频掉线自愈。

### 状态真源：`MpvPlaybackSnapshot`

- 新增 `Playback/Mpv/MpvPlaybackSnapshot.cs`：`MpvPlayer` 在事件线程上根据
  `mpv_observe_property` 维护一份只读快照（time-pos / duration / pause / paused-for-cache /
  core-idle / eof-reached / speed / volume / mute / cache-buffering-state / track-list/count /
  aid / current-ao / video-codec / audio-codec-name / hwdec-current）。
- `MpvEngine` 删掉自己维护的状态机（`_state` / `_pausedForCache` / `_cachePercent` /
  `_fileLoadedForCurrent`）：`State` / `IsPlaying` / `TimeMs` / `LengthMs` / `Rate` / `Volume`
  全部从快照派生。这样只有一处可能与 mpv 失同步。
- **为什么重要**：`mpv_get_property` 要拿 mpv 核心锁 —— 加载/seek/缓冲期间会阻塞调用线程，
  而读时间/时长的是 UI 线程的 500ms 进度心跳。改完之后 UI 线程不再碰原生接口
  （`MpvPlayer.TimePos/Duration/IsPaused/EofReached` 也改读快照，`VideoPreviewService` 受益）。
- 换片时 `ResetPerFileSnapshot()` 清掉每文件字段（`Load` 与 `START_FILE` 都调，含 `current-ao`）；
  `RefreshAudioTracks` 在 `track-list/count` / `aid` 变化与 `FileLoaded` / `PlaybackRestarted` 时重建音轨 id 缓存。

### 删除：画面冻结自愈与自动软解回退（死代码）

- 删掉 `Playback/VoutFreezePolicy.cs`、`Playback/SoftwareDecodeFallbackPolicy.cs`、
  `Services/PlaybackCompatibility.cs`、`Views/Windows/Player/PlayerWindow.VoutRecovery.cs`
  及对应测试。
- **为什么删**：判据是 `estimated-frame-number` 是否增长，但该属性在 mpv 源码（`player/command.c`）里就是
  `round(get_current_pos_ratio() * get_frame_count())`，而 ratio 来自 `playback_pts`（即 time-pos）——
  它恒等于 `time-pos × fps`，“位置在走但帧号不涨”永远不可能成立。mpv 也没有“已渲染帧计数”
  这种属性（`frame-drop-count` 只在 `framedrop=vo` 时计数，默认关闭）。
- 硬解回退现在由用户设置 `HwdecMode` 决定，不再自动切换。
- 同步修正文档：`docs/architecture.md` 自愈矩阵、`docs/development.md` 的 `BILIDESK_DEV_STALL_AT` 说明。

### 新增：音频掉线自愈

- 新增 `Playback/AudioOutagePolicy.cs`（纯逻辑）+ `Playback/AudioTrackSelection.cs`（纯逻辑）+
  `Views/Windows/Player/PlayerWindow.AudioRecovery.cs`，挂在 500ms 进度心跳上（采样降频到 1s）。
- 判据全部来自 mpv 观察属性：可用音轨 id 数（`track-list` 筛出）、`aid`（是否被丢回 `no`）、
  `current-ao`（音频输出是否掉了）。
- **与 VLC 版的关键差异**（不能照搬）：VLC 用 `Volume < 0` 当 aout 掉了的指纹 —— mpv 的
  `volume` 属性永远可读，那条判据在 mpv 上恒不成立；VLC 用 `AudioTrackCount > 1` ——
  mpv 的 `track-list/count` 含视频/字幕轨，不能当音频轨数用。
- 动作阶梯：`SoftReset`（重选音轨，不动 input/位置）→ `Rebuild`（重建 input，带地址保鲜）→ `GiveUp`（提示用户）。
  带 3s 掉线阈值、4s 沉降期、20s 健康后复位预算。

### `PlayerMedia` 类型化 + 信任边界校验

- 新增 `PlayerMediaKind`（`VodSingle` / `VodDash` / `Live` / `LocalFile`），`Validate()` 在
  `MpvEngine.Play` 首行调用：DASH 必须带音轨、直播不接受独立音轨、地址不能为空。
- `IsLive` 从可写属性变为派生（`Kind == Live`），不再靠“有没有音轨” / “是不是 http” 推断语义。

### 去掉 VLC 形状的 API

- `MpvEngineHost.Time`（setter 即 seek）→ 只读 `TimeMs` + 显式 `SeekTo(ms)`；
  无参 `Play()` 重载 → `Resume()`。调用点全部更新。
- 新增 `SetAudioTrack` / `AudioTrackIds` / `AudioTrackId` / `CurrentAo`。

### 测试

- 新增 `BiliDesk.Tests/AudioOutagePolicyTests.cs`（8 条）与 `AudioTrackSelectionTests.cs`（4 条）；
  `PlayerEngineTests.cs` 加 `PlayerMedia.Validate()` 一条。
- 删掉 `VoutFreezePolicyTests.cs`、`SoftwareDecodeFallbackPolicyTests.cs`。
- 本机 Linux 只能编译（`-p:EnableWindowsTargeting=true`，0 error 0 warning），
  `dotnet test` 需要 WindowsDesktop 运行时，测试与实机验证由 CI / Windows 机器完成。

### 2026-12-26 实机报告（预发布 -1）后的修复

- **换片不再清空 mpv 观察字段**：`ResetPerFileSnapshot()` 只清合成的 `FileLoaded/FileEnded/EndReason`。
  mpv 的属性通知是变化驱动的——新旧片 `aid`/`current-ao` 相同（如都是 `"1"`/`wasapi`）不会重推；
  清快照会让它们永远停在默认值，上层把正常流误判成音轨掉线（实机 F1 切 720P / F2 聆听模式）。
  `RefreshAudioTracks` 改为在事件线程现读 `track-list/count`、`aid`、`current-ao` 写回快照；
  `RefreshAudioTracks` 在 `FILE_LOADED`、`PLAYBACK_RESTART` 与 `track-list/count`/`aid` 变化时运行。
- **音频自愈放弃后停手**：`AudioOutagePolicy.GaveUp` 公开；放弃后 `HealAudioIfDead` 直接返回，
  不再每 1.5s 重选音轨刷 `[Audio] 自愈` 日志（F1/F2 附带修复）。
- **解码错误风暴收敛**：`DecodeErrorPolicy` 预算耗尽升级 `StreamBroken` 时记录 `_reseekIssuedAt`
  并遵守 30s 冷却，同批几十条解码报错不再每条都触发重建（F3：20s 内 120 次）。
- **解码错误风暴期间不在 UI 线程现读 mpv**：`HandleVideoStalled` 不再拼接 `_engine.Diagnostics`
  （它是一串 `mpv_get_property`，会等核心锁；F3 的 UI 冻结无标记路径就在这里）。
  诊断日志改由已有的引擎状态行覆盖；`MpvEngine` 的两处低频诊断恢复直接读取当前属性
  （`video-codec`、`hwdec-current`），避免换片后快照旧值误报。
- **快照写入后立即可读**：`MpvPlayer.SetDouble/SetFlag` 在同步写成功后立即更新快照
  （volume/speed/pause/mute），消除 seek 静音后读回旧值导致的 `音量写回未生效` 假警告（F5）。
- **关窗缓存清理移到后台**：`DisposePlayCacheSession` 用 `Task.Run` 删除缓存文件，
  避免数 GiB 缓存同步删除卡住 UI 线程（F4 关闭播放器后冻结的缓解；F4 启动后长冻结为
  报告中的未标记路径，尚未定位）。
- 文档：`player-debug.txt` 实际路径统一为 `%LocalAppData%\BiliDesk\player-debug.txt`
  （`AGENTS.md` / `docs/development.md` / `docs/verify-1.9.8-windows.md`）。
- 测试：`MpvStallAndLogTests` 新增「升级重建后同一批解码报错不再反复触发」；
  `AudioOutagePolicyTests` 补充 `GaveUp` 断言。

## 1.9.7 · 2026-12-15

本轮是**上游同步轮**（两轮预发布，供实机验证）：把上游 `main` 到 12-15 的一批修复与
功能挑过来。上游共 181 条非 merge 提交未进本分支，逐条比对后确认**真正缺的约 45 项**。
- **预发布 -1**：落掉其中"改动小、收益明确、与播放内核无关"的 14 组（19 个上游提交）；
- **预发布 -2**：接着落 B 组大件 8 组（21 个上游提交），并给上一轮几处做了配套。

搭好了骨架，就不再需要"下一轮再补"；仍未做的三块（控制栏浅色、下载增强、专栏与听视频）
见本节末。

### 会真出问题、必须修的

- **200% 缩放下封面重解码死循环，UI 线程挂死**（上游 `ab57365`）：请求侧解码宽度封顶 1280，
  但两处重解码判据拿的是**未封顶**的 `ActualWidth × DPI`——封面物理宽超过 1433.6px 时
  `NeedsRedecode` 恒为真，缓存命中 → 派 Apply → 判"还不够清晰" → 再 LoadAsync，
  参数一模一样而永不收敛。现在三处共用一个 `MaxDecodeWidth`，Apply 尾部改用
  「下一次请求会不会更大」的单调判据 `nextW > requestedWidth`。
- **托盘菜单点空白处关不掉**（`294ca3d`）：托盘菜单是从主窗口已隐藏的状态弹的，
  进程不在前台，WPF `ContextMenu` 自带的"点外面自动关闭"依赖鼠标捕获 + 前台激活，
  这个场景建立不起来。改为菜单打开期间挂一个全局低级鼠标钩子，关闭即摘钩。
- **播完页关掉相关视频后 UP 信息不居中**（`92145bb`）：内容列是固定宽居中的一条带子，
  头部 `WrapPanel` 默认铺满——有网格时铺满是对的，只剩头部一行时就贴左了。
  收/放相关推荐时同步切头部对齐（Stretch/Center）。
- **导出字幕点不动，且点完整窗鼠标失灵**（`7071329`）：字幕弹层是 `StaysOpen=False` 的
  Popup，自身握着鼠标捕获；里面的 `Button` 在按下瞬间又 `CaptureMouse()`，两者互相卡死——
  Click 永不触发、捕获却一直挂在按钮上。弹层里的操作项一律改成
  `Border + PreviewMouseLeftButtonDown`（新增 `PlayerGhostBorder` 样式）。
- **滚轮平滑改弹簧物理**（`c640e72`）：两级临界阻尼低通换弹簧解析解
  （mass 1 / stiffness 1600 / ratio 1.3），连滚在旧目标上累加并保留速度、反向清零换向、
  到边界夹取后交回引擎。本分支原有的「对齐整设备像素」逻辑保留。

### 新功能（WPF 侧，与播放内核无关）

- **字幕导出 SRT / TXT**（`ad8def6` + `a1a1613`，含上面那处 Popup 修复，SRT 空白分隔行修复
  `27b04a3`）：字幕弹层新增「导出字幕…」，取当前字幕轨的全部 cue 按 SRT / TXT 落盘。
  SRT 解析顺带修掉"块之间只有空格/制表符的分隔行被当成正文"——那会把下一条时间轴并入上一条。
- **评论/弹幕里的空降时间点可点**（`eb4c2bf`）：评论正文识别 `03:45` / `1:02:03`
  （半角全角冒号都认）并渲染成可点文字，点击跳到对应位置；弹幕正文里的时间点描金色下划线，
  点整条弹幕跳转、悬停给手型；直播不参与。**弹幕层是 `IsHitTestVisible=False`，收不到鼠标事件**，
  所以命中判定按 `TranslatePoint` 的几何算，只对带时间点的弹幕做（绝大多数直接跳过）。
  超长 / 时长未就绪 / 直播三种情况各给一条 toast，不做夹取（夹到结尾等于莫名播完）。
- **图片查看器重做**（`44409cf` + `0ef943f` + `1feaa38`）：无边框沉浸式查看器，1280 预览先上屏、
  按体积自动升级原图（限 32MiB / 64M 像素，解码再夹 8192 边长 / 16M 像素），模糊铺底、
  底部工具条、拖动翻页、相邻预览预取、保存/复制与分类错误提示；记住窗口大小/位置/最大化
  （`SettingsStore` 新增五个字段：width/height/left/top + maximized，读盘按播放器同款规则清洗）。
  顺带把**鼠标侧键**做成可配项：总开关 + 两个方向各选鼠标键（不使用 / XButton1 / XButton2 / 中键），
  主窗口每次鼠标按下现读配置，改完即生效；图片查看器与评论卡片都支持侧键退出。
- **搜索分类位置不够时收成圆钮**（`aac36da` + `028d857`）：原来窄窗口下
  `UpdateFilterRowVisibility` 直接把类别胶囊 `Collapsed`——分类整条消失，看不到当前类别也切不了。
  改成 `KindTabsBox.IsCompact`：收成与排序圆等高的圆钮常驻、点开才长成整条胶囊；
  展开后若会撞到搜索框就把搜索框藏起来、收起后原样放回。判据全部收进
  `Helpers/SearchFilterRowPolicy.cs`（纯函数 + 单测）。
- **搜索卡支持联想词**（`58ec006`）：新增 `/x/web-interface/suggest` 拉取
  （WBI 签名失败退回无签名请求），去重截断收口在 `Helpers/SearchSuggestionPolicy.cs`。
  联想词是辅助列表，远端失败只写 trace，不把 `code -352` 甩到搜索卡里。
- **视频卡片响应式网格**（`6fecff1`）：视频卡最小宽 220 → 260、间隔 16 → 20，
  按可用宽度均分铺满**且末行左对齐**；海报卡（竖封面）单独用 220 —— 3:4 封面用 260 会大得离谱；
  窄窗保底 2~3 列不让一张卡撑满整行；保留 24px 迟滞吸收滚动条显隐（否则一滚就少一列）。
- **窗口控制按钮改方形悬停块 + 线性图标**（`5e0bbd7`）：三颗按钮 46×44、悬停块与标题栏同高，
  图标由 Segoe 字形换成 20×20 线性矢量，关闭键悬停固定危险红 + 白叉。
- **UP 主主页加私信入口**（`8e30040`）：看自己主页时隐藏；点击切到消息页并直接打开该会话，
  从未聊过时建占位会话，能直接发首条私信。
- **内置默认界面字体**（`c0bcd80`）：主字体抖音美好体 + 中文回退 HarmonyOS Sans SC，
  以 WPF `Resource` 方式随程序集打包，用户不用装。**代价是安装包多约 26MB**；
  `UiFont.DefaultSource` 常量随之换成 `DefaultFamily` / `DefaultFamilyList`。

### 移植时的取舍（与上游不一致的地方）

- **没进这轮**：控制栏减负 + 浅色控制栏（`3ecf37a`，含 `4200069` 的听视频浅色）——
  要改 19 个 `PlayerChrome*` 令牌 + `ThemeService` 覆盖字典 + 播放器控制栏 XAML，
  而本分支的 `PlayerWindow.xaml` 与上游已差 1600 行，必须手工重排控制栏，等有 Windows 机器时做。
- **VLC 专属，跳过**：`3b3f974` 本地回放缓存（本分支 `BufferPolicy`）、`06b75cd` seek 回初始位、
  `4883b88`（`VlcCore`/`SeekStabilityPolicy`/`PauseResumeReloadPolicy`）、`fbf3259` 重采样默认值、
  `e84392a` libvlc `Static` 宿主窗口白底闪白、`f9bb23e` VLC 实例级 mute。
- **本分支已另做，无需移植**：`d73978a`/`9d5fc0f` SponsorBlock（已按新数据源重做）、
  `68cb18d` UP 头像代次（本分支 `Loading.cs` 用 bvid 判据修掉）、`f25f5c2` 窄窗自适应（已在
  `Responsive.cs`）、`7896eff` 浮层几何（本分支浮层不用 `PointToScreen` 相减）、
  `b11c68a` 诊断冻结计数（本分支诊断已分叉）。
- **占位符说明**：`PlayerGhostBorder` 落在 `Themes/PlayerWindowResources.xaml`
  （本分支 `PlayerGhostTextBtn` 在那儿，上游在 `PlayerWindow.xaml` 顶部资源）；
  `SettingsStore` 已拆成多个 partial，上游对 `SettingsStore.cs` 的改动按职责分头落到
  `SettingsStore.Properties.cs` / `.Player.cs` / `.Persistence.cs`。

### 预发布 -2 追加：B 组大件（21 个上游提交）

**骨架屏**（`6e86312 962ebd6 b5e35b2 bc8f0a7 f551be3 27439ec c8966d2 ae97260 e012924 b222ca0`）
- 基础设施：`Helpers/SkeletonPolicy.cs`、`Models/SkeletonMotion.cs`（三档动效：跟随系统 /
  总是 / 从不）、`SkeletonHost` + 视频卡/海报卡/列表行/详情头/动态卡五个占位控件；
- 判据统一是 `SkeletonPolicy.ShouldShow(Loading, 列表条数)` = "正在加载 × 列表为空"——
  追加下一页时列表非空，那时该看的是已有内容；
- 首页/搜索/分区/收藏/历史/稍后再看/关注/消息/动态/UP 主页/番剧/缓存，以及播放器的
  相关视频/评论首屏/合集都接入了。**流内骨架用 `FillHeight` 而不是外层 `Height`**：
  外层 Height 与内层显隐无关，收起后会留一块空白（`27439ec` 修的就是这个，
  `c8966d2` 用资源契约测试钉死"页面不许给 SkeletonHost 写 Height"）；
- `LoadingRing` 改为按可见性起停动画（不可见即停，省一份常驻时钟）。

**首次启动设置向导（14 页）+ 弹幕描边页**（`edf9516 e3de232`）
- `OnboardingWindow`（自绘标题栏）+ `OnboardingCatalog`/`OnboardingPageRenderer`/插画；
- **只记"看过没有"**（`OnboardingSeen`，空串 = 没看过），不再比版本号；落盘键名沿用
  `OnboardingSeenVersion` 兼容老配置；`MarkOnboardingSeen` 必须**同步** `SaveNow`——
  异步落盘排在下次启动之后就等于没写；
- 启动时在 `main.Show()` **之后**非模态 `Show()`、Owner = main：先弹向导会被 WPF 认成
  `Application.MainWindow`，一关它进程就退出（当年免责声明窗口踩过同一个坑）；
- 设置 → 关于里加「重新打开向导」；弹幕页四档直接用播放器同款 `DanmakuOutlinedText`
  做实时预览（预览底改亮色渐变才看得出四档差别）。

**多账号切换 + 合集订阅**（`3c782d9 86357f7`）
- `AccountStore`（`accounts/<mid>.json` + `accounts.json` 索引），`session.json` 继续表示
  "当前生效会话"——于是 `ApiClient`/`WebView2Service` 与全部 `Session.Changed` 订阅者零改动；
- 主窗口账号面板（遮罩 + 行点击切换 + 行尾移除）、登录窗口"添加账号"模式、设置页入口；
- 切号面板显示真实头像与昵称：`GetJsonAsync` 增 `cookieOverride`，非空时用指定账号 Cookie
  且**不再叠加当前会话的设备指纹**（那是另一个账号的指纹，混进来反而弄脏风控特征）；
- 合集订阅：UP 集合页与播放器合集面板可订阅/取消，播放器里订阅态属于"这一片"，换片先收起再查。

**弹幕描边四档 + 位图缓存**（`6d46957 3d29e0b 9320207`）
- `Helpers/DanmakuTextEffect.cs`（重墨 / 描边 / 45°投影 / 关，枚举值不可再动）、
  `Views/Controls/DanmakuOutlinedText.cs`（几何描边渲染，**不挂 Effect**）；
- 弹幕正文改由「若干段 `DanmakuTextRun`」描述，TextBlock（关档）与几何描边两条路径共用
  同一份——各段颜色/字重/下划线（时间点、自己的弹幕）只定义一次；
- 几何描边逐帧平移每帧都要重新光栅化：给每条弹幕挂 `BitmapCache`（`RenderAtScale` 跟随 DPI），
  实测同屏 30 条 34fps → 111fps、60 条 17fps → 106fps；关档 TextBlock 也统一挂（CPU/帧 6.2→4.6ms）；
- **默认配置定稿**：胶囊底衬默认**关** + 文字效果默认**重墨**（AppSettings 与 SettingsStore
  两处读写契约同改，`_danmakuPill` 与 `DefaultLaneHeight` 跟着对齐）。

**评论/弹幕里的空降时间点可点**（`eb4c2bf`）
- 评论正文识别 `03:45` / `1:02:03`（半角全角冒号），渲染成可点文字；弹幕里的时间点描金色下划线、
  点整条弹幕跳转、悬停手型；直播不参与；
- 弹幕层是 `IsHitTestVisible=False`（不能截走视频区手势），所以命中判定按 `TranslatePoint`
  的几何算，只对带时间点的弹幕做；
- 点弹幕时间点要**撤掉激活点击补偿**并记时刻（`_danmakuSeekHandledAt` 600ms 窗）——
  从别的程序切回来时补一次暂停，表现为"跳过去又立刻暂停"；
- 超长 / 时长未就绪 / 直播三种情况各给一条 toast，不做夹取（夹到结尾等于莫名播完）。

**发送点播弹幕 + 自己的弹幕高亮**（`48c6667`）
- 控制栏发弹幕入口（直播/本地文件隐藏），面板放**视频浮层内**而不用 Popup ——
  输入框在独立 Popup HWND 里时中文输入法候选窗会跑到屏幕左上角；
- `Helpers/VideoDanmakuSendPolicy.cs` 收口 100 字归一化与错误码转中文；发送成功后补进时间轴
  并立即上屏（金色描边 + 「我」徽标），重新加载/改过滤后 `MergeMyDanmaku` 并回本地条目并判重；
- 发送按钮用 `Border + PreviewDown` 避开 `ButtonBase` 抢鼠标捕获导致 Click 不触发。

**应用内 B 站链接播放**（`308c58f`）
- `Services/BiliMediaRouter` 接在 `LinkLauncher.OpenInBrowser` 之前：BV/av（含 `?p=N` 分P）、
  番剧 ep/ss、直播链接在应用内打开，接管不了才走原来的浏览器逻辑；「用系统浏览器打开链接」
  这个开关从此**只影响普通网页链接**；
- 分P 支持：`PlayVideo(..., page)` → `_pendingPage` 由 `LoadVideoAsync` 拿到 pages 后换算 cid
  并**用完即清**；同片已在播时按 `?p=N` 直接换段；`isFirstPage` 改用解析后的 `_currentCid`
  （旧判据 `cid <= 0` 会把第 2 个 P 误当首 P 去命中短视频缓存）。

**私信页离屏降级 + 弹幕逐帧去冗余写入**（`a77d5be`）
- 私信列表是非虚拟化 `ItemsControl`，长会话几百条 `RichTextBox` 常驻——离视口足够远的消息
  换成空模板、销毁视觉树，只冻结高度（复用评论区做法）；插入后的滚动补偿改用
  `MessageWindow.AnchorCompensation` 纯函数，但落点仍走 `DevicePixels.SnapFor`（整设备像素对齐）；
- 弹幕逐帧写位置前先比对，没变不写 DependencyProperty。

### 仍未移植（第三轮）

- **控制栏减负 + 浅色控制栏**（`3ecf37a`，含 `4200069` 的听视频浅色）：要改 19 个 `PlayerChrome*`
  令牌 + `ThemeService` 覆盖字典 + 播放器控制栏 XAML，而本分支 `PlayerWindow.xaml` 与上游
  已差 1600 行，必须手工重排控制栏。
- **下载增强（参照 BiliSail）**（`b52b590`）：选集 / 编解码与音质轨道 / 分轨与附属文件 / 断点续传；
  12-15 那批下载修复（`03f0766 a2df20f 6fe11c1 4538dc6 14d872b 9cd0d36`）都建立在它之上，
  本分支 `VideoDownloader.cs` 与上游该提交前版本差 702 行、且没有 `DownloadSidecars`/`VideoTrackPaths`。
- **补齐专栏 + 听视频 + 睡眠定时器 + 搜索历史**（`257e60d`，59 个文件 5078 行）+ 专栏拖选复制
  （`0eaf90d`）：本分支还没有 ArticlePage；听视频那 597 行与我们已重构过的 `Listen.cs` 深度冲突。
- **卡片悬停视频预览**（`ea92d63 d2f9924 f9bb23e`）：上游用第二个 `VlcMediaPlayer`，
  本分支得用第二个 libmpv 实例重写。

## 1.9.6 · 2026-12-12

本轮是重构轮：消除重复实现、修补已知缺陷，并把播放内核的命令通路改成异步。
经三轮预发布（-1 → -3）实机验证后收口，与 12-11 那批一起成为 1.9.6 正式版。

### 播放内核：命令改走 `mpv_command_async`

`loadfile` / exact seek / `stop` / `audio-add` 原来都走同步 `mpv_command`，而它会阻塞到
播放内核就绪——在慢 CDN 上能卡几秒到无限长，被阻塞的正是 UI 线程（audio-add 早就为此
挪去了线程池，主路径却一直没挪）。后果就是"起播时窗口假死""拖进度条一顿一顿"，而且
冻结报告里只能写"(未标记)"。

改为 `mpv_command_async` + `COMMAND_REPLY` 收尾：命令参数打包成**单块**非托管内存（指针表
+ 连排 UTF8），一直持到回复到达才释放——保守地假设 mpv 可能延后读它，少释放一次只多占
几十字节，早释放一次就是原生堆损坏。audio-add 因此不必再借线程池，`_audioAddInFlight` /
`_audioIdle` 那套在途计数整条删除。同时：异步命令的失败码改在回复里落日志（以前只在
同步返回值里判断，异步化后不记就真的丢了）；事件队列溢出补一条日志（溢出会静默丢
`time-pos` / `eof-reached`，状态会停在旧值上）。

起播入口补上 `DiagnosticsState.BeginUiOperation("起播")`——冻结看门狗靠这个标记判断卡在哪，
这是用户点得最频繁的入口，不能永远是"(未标记)"。

### `END_FILE` 归属判定

换片瞬间（切清晰度、自愈重建、自动连播）旧 input 也会发 `END_FILE`，而它到达事件线程的
时机可能晚于新片的 `START_FILE`。原来一律按当前 input 处理：新片刚起播就被标成"已播完"、
或弹上一条的错误遮罩、或误触发连播。现在按 load 代次判断，旧 input 的结束事件直接丢弃。
（`eof-reached` 属性那条路早就有 `_fileLoadedForCurrent` 守卫，这里是同一个坑漏了一处。）

### 设备指纹代次

退出登录清指纹、搜索撞风控换指纹都是同步的，而"领指纹"是一次网络往返。在途的那次回来时
会把**刚被清掉**的身份又写回内存与磁盘——而清指纹的整个意义就是"别让内存带着磁盘没有的
指纹"。加一个代次：进闸时记下，落盘前比对，过期即丢。

### 配置/登录态损坏不再静默

`settings.json` 读不懂时改名成 `.corrupt-<时间戳>` 保留并报错。以前只是回落默认值，而下一次
`Save()` 会经 `AtomicFile` **原子覆盖**同名文件——用户手调的画质、快捷键、下载路径一点都
救不回来。只有 `JsonException`（确实读不懂）才隔离文件；杀软扫描/占用这类 `IOException`
只记日志、不动磁盘上的文件。

`session.json` 写盘失败补 `App.ReportError`：同一条链路上另外两道闸门都留痕了，写失败更
不该静默——"扫码成功、重启仍未登录"必须在 `errors.txt` 里有线索。

### 写接口的错误文案

`POST` 路径原来自己手写一遍 JSON 解析与异常处理，于是超时（`HttpClient.Timeout` 抛的是
`TaskCanceledException`）把 .NET 的英文原文 `The operation was canceled.` 当业务错误甩给用户，
而读接口那边专门做了中文归类。抽 `ParseEnvelope` / `ClassifyFailure` 两份共用，顺带把
`code` 的解析统一到 `ToInt32`（服务端会把整数字段下发成 `12.0`，`GetInt32()` 对浮点直接抛）。

### 重复实现收敛

- `K` / `Keys` / `Fade` 原来在首页与搜索页**逐字复制**两份（连注释都一样）→ `Helpers/Ui/Anim.cs`，
  删除 `HomePage.Animation.cs`；两个页面只加一行 `using static`，调用点零改动。
- 三个页面各写一份的 Tab 下划线滑动 → `Helpers/Ui/TabIndicatorMotion.cs`（保留 6px 内缩、首帧
  不播动画、连点续滑）。
- `LoginWindow` 三处逐字相同的弹窗 → 统一走已有的 `App.MainVm.OpenLoginWindow()`。
- 删除单实现的自造接口 `IPageTransitionStrategy` 与全仓零引用的 `PageTransition.StrategyName`。
- 更新弹窗里两处 `Process.Start(UseShellExecute)` 改走 `LinkLauncher.OpenInSystemBrowser`：
  地址来自 Release 数据且会经用户可改的镜像前缀，必须复用那道 http/https 校验。
- `UserCenterPage` 被返回栈复用后"屏蔽后自动补页"永久失效（订阅在构造里挂、`Unloaded` 解掉就
  不再重挂）——订阅/退订收进 `Loaded`/`Unloaded`，幂等重订。
- `VideoListSelectionViewModel` 的 `Clear()` 抛的是 `Reset`（`OldItems` 为 null），原来只处理
  `OldItems`，等于旧条目上的 `PropertyChanged` 永远不解绑——而 `Clear` 是翻页常态路径。

### 预发布 -2 追加（拿到第一份实机诊断报告之后）

第一份报告确认了异步命令那条改造是干净的（冻结 0 次、9 次 seek 全部落地、8 次换流的
END_FILE 只被丢弃在真实换流那一拍），于是把剩下的问题按"有触发条件"和"纯组织性"分开做完。

**会真出问题的八处**
- `MpvEngineHost.OnSurfaceReady` 里的起播不再 `_ = Play(pending)`：引擎初始化失败的异常
  会从 UI 线程直接触发的 `SurfaceReady` 里逃出去，返回值也被丢掉。现在就地兜住并报错。
- `SponsorSegmentService` 的在飞查询不再绑第一个调用方的 `CancellationToken`：第二个调用方
  只是 await 同一个 task，前者一取消（换片/关窗）它就作废 —— "同一部片子第二次永远拿不到片段"，
  空降助手静默失效。共享查询改用 `None`（HTTP 自带 8s 超时），各自 token 只等自己那一段。
- `PlaybackProgressService.GetLocal` 返回副本（原来把字典里那份可变实体直接交出去）。
- `AsyncFileWriter` 第一次落盘失败上报：磁盘满/目录只读时设置与播放进度会永久写不进去，
  `errors.txt` 里一个字都没有。
- 搜索风控页判定不再读单例上的 `_lastNonJsonBody`：后台动态轮询与用户搜索是并发的，
  先失败的那次会读到后一次留下的 body —— 真风控页被当成解析失败（降级链不走）。
  顺带修掉判定本身的洞：`TrimStart()` 修不掉 BOM（`char.IsWhiteSpace('\uFEFF') == false`），
  带 BOM 回页面的服务端会让降级链彻底失效。
- 短代码扫描上限统一到 `MsgContentParser.MaxShortcodeLength`：评论那处写的是 `<= 40`
  （允许 41 字符），私信/动态是 `< 40` —— 同一个方括号在这里当表情、在别处当文字。
- `UiFont` 导入目录名改用 `FileNameUtil.Sanitize(…, maxLength: 60)`：原来自己实现一遍 60 字硬截，
  漏了"别把 emoji 代理对切成两半"和 Windows 保留设备名。
- `DanmakuParser` 的 length 检查改 long 相加：`_pos + len` 在 int 里溢出成负数会绕过越界检查，
  再被外层 catch 当成"数据损坏"吞掉 —— 弹幕安静地少一段。

**二进制路径**
- MP4 盒子遍历**字节层与文件层各三份**合一到 `Helpers/Mp4Io`。合并不只是消重复：
  三份对 `largesize` 的口径互相矛盾（一个停下、一个 `checked(...)` 抛 `OverflowException`、
  一个静默截断），而调用方全在读用户磁盘上的 mp4。现在口径统一成"遇到不一致就停、不抛"。
  文件层保留 long 偏移（下载产物可能超 2GB），所以不与字节层合并成同一份。
- 顺带修掉一个真 bug：`Mp4ChapterWriter` 的顶层读取器把 `Header` 丢了，largesize 盒会被当成
  8 字节头，`PatchBoxes` 于是把子盒起点算在盒头中间。
- `DashRemuxer` 不再丢掉 `tfhd.base_data_offset`（ISO 优先级）、补样本起点下界校验、
  临时文件改唯一名（固定 `.tmp` 会让同一部片子的两次并发合流互踩）。

**测试**：三条产出二进制的路径从零测试变成 **+40 条用例**（合流 / 章节读写失败分支 /
弹幕 protobuf 越界 / MP4 盒子枚举 / 风控页判定）。夹具是 ffmpeg 造的两份真实分片 MP4
（21KB，刻意做成两种 tfhd 形状，生成命令写在 `BiliDesk.Tests/fixtures/README.md`），
断言用测试侧自己写的 box 读取器，不复用产品实现。

**纯组织性**
- `PlayerWindow.Comments.cs`（2263 行）按职责拆成 5 个分部，
  `PlayerWindow.Playback.cs`（1783 行）拆成 5 个分部；逐行核对过类体重拼后完全一致。
- `DeferredFill`（6 个页面在用、`DeferredFillBatch` 还有单测）从 `Views/Pages/HomePage.*`
  挪到 `Helpers/Ui/`。

### 预发布 -3：FlowDocument FailFast 的一处**假设性**修复

先说结论：这一版动的是那个进程级崩溃（事件查看器 `ID 1025`，栈在
`MS.Internal.PtsHost.TextParaClient.RenderSimpleLines` 的 `Invariant.FailFast`），
但**它只是假设，不是我验证过的修复**——崩溃在 Linux 上复现不了，判据只能是你实机还遇不遇到。

已经查明的部分：这条 FailFast 的语义是"PTS 在 Format 阶段算出的行，与 Arrange 阶段重新
校验视觉时对不上"，而它在这个仓库里三次出现的原因全是同一类——**在布局/渲染过程中改文本树**：

- `PagePadding` 被 `FlowDocumentView` 在排版中从 0 改成 5,0,5,0（#155/#157/#158）；
- `Unloaded` 里同步 `Blocks.Clear()`（模板切换时正处在布局中）；
- 离屏释放/恢复在检索回调里同步清/建 `Blocks`。

这三处都改成了"排到 `DispatcherPriority.DataBind` 再动文档"。剩下**唯一还同步改文档**的地方
是行距：`UiTextScale.BindRichTextLineHeight` 会写 `Document.LineHeight`，而它由
`OnPropertyChanged(FontSizeProperty)` 触发 —— 字号来自 `DynamicResource`，
换主题 / 改字号正是"重排 + 滚动"同时发生的时刻，那个上下文我们**保证不了**不在布局里。
`LineHeight` 又恰好直接决定行框高度，改它正是"行长度"这条不变量的正面。

所以本次：三处一模一样的"设计字号反推 + 幂等判断"收进 `Helpers/Ui/RichTextLineHeightSync`，
真正的写入一律排到 `DataBind`（与其它三处同一条纪律）。顺带消掉三份重复实现。

**如果这一版之后仍然崩**，说明原因不在文档属性的变更时机上，下一步应该是把评论正文从
`RichTextBox + FlowDocument` 换成不依赖 PTS 的渲染（只读文本用 `TextBlock` + `InlineCollection`，
或者自绘），那是一个单独的大改，不塞在收口版里做。

### 设置页单行控件统一高度

「自定义标注服务器」与「自定义镜像地址」这两个输入框原来是内容撑高（`FluentTextBoxStyle`
是给多行框用的，`Padding 10,8` + 顶对齐），而同一张卡里的下拉框固定 34 —— 两行并排就是
"下拉框比输入框高/矮一点"，看着像没对齐。

新增 `SettingsControlHeight`（34）令牌，`SettingsComboStyle` 与新的 `SettingsInputStyle`
共用它；输入框在固定高度里靠 `VerticalContentAlignment=Center` 居中而不是拿上下 padding
去凑（字号令牌一变就会戳出或裁掉），左内边距 12 与下拉框内容对齐。旁边那颗「测试连接」
按钮也用了同一个高度令牌，否则它比输入框矮 4px，反而更显眼。

### 实机验证重点

1. **起播、拖进度条是否不再卡 UI**；松手后画面是否只跳一次。异步化之后失去了"同步阻塞"
   这道天然节流，理论上可能出现 exact seek 积压（若命中，修法是在 `MpvEngine.SeekTo` 做
   latest-wins）。
2. 连续快速切清晰度 / 自动连播后，在 `%TEMP%\player-debug.txt` 搜 `上一条 input 的 END_FILE 已丢弃`：
   换片瞬间出现一次属正常；**同一条视频播放过程中反复出现**即命中缺陷（会丢自动连播/错误提示）。
3. 退出登录再登录、搜索撞风控后，buvid 的内存与磁盘是否仍一致。
4. 三处 Tab 下划线：首帧不抖、位置含 6px 内缩、连点从半路续滑。
5. `errors.txt` 是否出现 `settings.json.corrupt-*`（正常不该出现）。

### 附：2026-12-11 那一轮（预发布 v1.9.6-mpv-pre-20261211-1 ~ -3）

本轮从上游 `main` 挑了几项与本分支兼容的修复移植过来，**不含**字幕导出与卡片悬停视频预览
（前者不需要，后者原实现依赖已移除的 VLC，另行评估）。版本先以预发布交付实机验证，
确认后再收口正式版。

### 空降助手：设置页可测试社区服务器连通性

参考 BiliPai 的做法，在「自定义标注服务器」旁加「测试连接」按钮，打
`GET /api/status/uptime`（与取片段共用独立、不带 Cookie 的 HttpClient）。
地址留空时依次测主站与镜像再合并结论 —— 主站挂了但镜像还活着时播放仍然可用，
只报主站失败会误导用户。5 秒硬超时，失败降级成文案，不弹窗、不改播放状态；
地址改动会清掉上一次结论，避免拿旧结果判断新节点。

### 播放器信息栏列宽跟随软件缩放（issue #161）

写死的 400 DIP 列宽在 125%/150% 软件缩放下只剩 320/266.7 逻辑宽，字号缩放一叠加就把
「稍后再看」末字与「N人正在看」挤出面板、被 ScrollViewer 横向裁掉。改为列宽 = 400 × 倍率，
面板逻辑宽恒为 400；常规窗口下限、详情栏展开下限与自动收栏阈值一并随倍率计算。
元信息行由不折行的 StackPanel 改成 WrapPanel，分隔点挪到日期组末尾并随人数显隐。

纯逻辑落在 `Helpers/PlayerInfoPanelWidth.cs`，新增单测覆盖 80~150% 全档位的列宽/下限、
单调性与边界夹取。

### 评论区 @提及跳转

只读 RichTextBox 点击 @提及时鼠标捕获会留在链接/文本框上，导致之后点任何位置都被重定向回
那条链接（表现为"点哪又跳一次主页"、返回键失灵）。RichTextBuilder 在 Up 与 Click 两条路径
都安排延迟释放，并按宿主 RichTextBox 判断捕获归属，不误伤滚动条/弹层的拖动。
导航入口加 `IsShowingUserSpace(mid)` 去重，同一个主页不再被重复压栈；播放器关窗时也主动释放。

### 无头像视频回退默认占位

换到没有头像 UP 主的视频时，空 URL 分支从直接返回改为重置默认占位图，避免残留上一条的头像。
当前分支已有的 bvid 归属闸保持不变（比上游的代次计数更精细）。

### 吸顶胶囊 Tab 栏描边

CardBorderBrush 只有 8% 黑，胶囊压在白底/亚克力上几乎看不出边界。新增 `TabCapsuleBorderBrush`
（浅色 20% 黑 / 深色同档白），只服务历史/收藏/搜索/设置页的吸顶胶囊与两颗胶囊控件，
不动卡片和输入框的边框。

### 字体下拉分帧加载

打开设置页时同步枚举全部系统字体并为每一项建 FontFamily 实测上百毫秒，是"点设置页卡一下"的来源。
改为首次展开字体下拉时才分批（每批 24 项、`DispatcherPriority.Background`）补齐全表；
立即加入当前生效的字体，避免 `SelectedItem` 变空。

★ 实机验证清单（CI 验证不了）：播放器打开状态下切 80%/125%/150% 软件缩放，看列宽、
窗口下限、自动收栏阈值、简介折叠与评论卡片补位；评论区 @提及点击后的捕获释放与重复打开/返回；
深浅主题下 6 处胶囊描边；换片为无头像视频时的占位头像；设置页打开不再卡顿且字体下拉展开后能滚到全表。

### 切页 / 刷新推荐流后文字发虚零点几秒

用户报“以前以为只有滚动评论区会发虚，现在发现切导航、刷新推荐流也一样，要等一会才正常”。
两个新场景在代码里是同一条链：

- **切导航/进内嵌页**（`Helpers/Ui/PageTransitionStrategies.cs`）：新页内容同时播 `Opacity` 0→1（170ms）
  与 `TranslateTransform.Y` 8→0。`Opacity < 1` 让整棵子树进离屏图层，图层又被小数位移重采样
  ⇒ 整页文字发虚；动画收尾 `ResetVisual` 撤掉动画与位移后立刻清楚，时长恰好对上。
- **刷新推荐流**（`Views/Controls/VideoCard.xaml.cs`）：刷新是换一批**新** item，每张卡 `OnLoaded`
  都命中 160ms 淡入（`_seenItems` 只挡“切 tab 重建”），整屏卡片连同标题一起软 160ms。

本版先修“中间帧落在小数设备像素”：入场位移改为逐帧对齐**整设备像素**（新 `EntryMotion`，纯数学，
新增单测 `EntryMotionTests`），缓动曲线仍是原来那条 `CubicEase(EaseOut)`，观感不变。
另加两个实机 A/B 开关（`BILIDESK_NO_ENTRY_FADE` / `BILIDESK_ENTRY_SNAP`，见
`Helpers/Ui/EntryEffects.cs` 与 `docs/development.md`），用来在实机上分开“透明度图层”与“小数位移”
两个因素—— 默认值保持现有观感，确认主因后再决定要不要去掉淡入。

★ 评论区滚动发虚**不在这条链上**（`CommentCardView` / `CommentSection` 里没有任何透明度动画，
滚动偏移也已对齐），仍未定因；`BILIDESK_NO_COMMENT_RELEASE=1` 是下一步的对照实验。

★ 实机验证清单（CI 验证不了）：125% DPI × 材质开/关，切导航、进内嵌页返回、刷新推荐流、
切首页 Tab，看文字是否还会在零点几秒内发虚；再分别加 `BILIDESK_NO_ENTRY_FADE=1`、
`BILIDESK_ENTRY_SNAP=0` 各跑一轮，确认两个因素的影响。

## 1.9.5 · 2026-12-11（正式版）

### 新增：空降助手（社区节点版，替代已停服的同一功能）

上一版删掉这个功能，理由写得很清楚：原数据源（`bsbsb.top`）已停运，留着只会白等一次请求，
并且**持续把每条视频的 BV 号明文发给第三方**。这两条现在都不成立了：

- **数据源换了主体**：原作者 `hanydd/BilibiliSponsorBlock` 于 2026-12-04 因合规通知停服下架，
  社区从 2026-12-05 接手为 `BilibiliSponsorBlock` 组织（`plugin` / `server` / `server_list`），
  主站 `bsb.prts.cc` + 镜像 `bsb.mugendaimewtype.com`，数据库继承原站。
- **隐私面变了**：内置节点现在走**隐私哈希端点** `GET /api/skipSegments/{sha256(bvid) 前 4 位}`，
  服务端只看到一个 4 位十六进制前缀，拿不到 BV 号（这正是上游 SponsorBlock 在 YouTube 上的设计）。
  旧实现只用了 `?videoID=<BV>` 明文查询 —— 当时那是唯一可用的老协议。

本轮实现要点：

- 纯逻辑提到 `Playback/SponsorSkipPolicy.cs`（挑哪些片段 / 这一拍该不该跳），可单测；
  数据源 `Services/SponsorSegmentService.cs`（主站 + 镜像 failover、429 按 `Retry-After` 冷却、
  只缓存成功结果、并发合并、8 秒硬超时且**不挡起播**）；模型与类别表 `Models/SponsorModels.cs`。
- 只读：不投票、不提交、不带账号信息（独立 HttpClient、不共享 Cookie 容器）。
- 类别可配（恰饭 / 自我推广 / 开场 / 结尾 / 预告回顾 / 离题），进度条上按类别上色。
- 跳过时右上角提示 6 秒并带「撤回」；撤回后该片段不会再被自动跳走。
- 新增设置 `SponsorBlockEnabled` / `SponsorBlockCategories` / `SponsorBlockServerUrl`
  （默认关 / 默认 sponsor / 默认空 = 内置节点），四处按约定同步（含搜索索引）。
- 36 项单测钉住协议细节与判定边界（前缀碰撞、`actionType: full`、负票数、别的分 P、
  429 的 `Retry-After`、畸形响应不算"没有片段"）。

★ 实机验证清单（CI 验证不了）：开播即有广告的视频能否一起播就跳、切分 P 后不串片段、
  拖进度条期间不抢跳、撤回能回到片段开头、自定义服务器填错时不影响播放。

## 1.9.4 · 2026-12-11（正式版）

> 1.9.4 先以一连串预发布（`-20261209-1/2/3` → `-20261211-1/2/3/4`）交付实机压测；本节是正式版包含的全部变更。
> 本轮是一次全模块审查之后的收口，
> 修的都是「失败了但看起来成功了」这类缺陷（签名重试、分页丢页、封面永久灰、下载半截文件、重试死路），
> 并补了签名幂等与设置持久化的契约测试。

一轮全模块审查之后修的"失败了但看起来成功了"这类缺陷。

### 静默失效 / 静默丢数据

- **WBI 重试必带坏签名**：`SignParams` 原地写 `wts`/`w_rid`，而摘要是对**全部键**排序拼串算的。
  -403 刷新密钥、-412 退避、搜索 voucher/降级链都复用同一份字典 ⇒ 第二次签名把上一次的 `w_rid`
  算进摘要，重试请求的 `w_rid` 必然不被服务端接受（`getDanmuInfo` 硬校验，等于补救从不生效）。
  改成先剔除 `wts`/`w_rid` 再签（幂等），并补 `ApiSigningTests` 钉住。
- **下载兜底取 `durl[0]`**：长视频被服务端切成多段时只保存第一段，还按成功上报 ⇒ 用户拿到播到
  一半就没了的 MP4。改成与 `FetchMuxedAsync` 同一判据：不是单段就明确失败。
- **封面永久灰到重启**：`CoverLoader.LoadAsync` 在"磁盘缓存命中 + abandoned"分支上同步跑完，
  `finally` 里的 `InFlight.Remove` 发生在登记之前，于是表里留下一个已完成的 null 任务，之后每次
  加载都命中它。登记时补一条"已完成就立刻移除"。
- **HTTP 超时被当成用户取消**：`HttpClient.Timeout`（15s）抛的是 `OperationCanceledException`，
  `GetJsonAsync` 只 catch `HttpRequestException`，于是字幕链路把超时静默当"已取消"，其余接口把
  .NET 英文原文甩给用户。补 `catch (OperationCanceledException) when (!ct.IsCancellationRequested)`。

### 分页状态

- **页码在请求前自增**（直播/追番/热门）：失败或被丢弃后页码已烧掉，下一次"加载更多"直接跳到
  N+2，第 N+1 页永远拿不到；追番那一路还会因 `_bangumiLoading` 闸门连请求都不发。改成局部变量，
  成功落地后才提交。直播失败不再把 `LiveHasMore` 置 false（一次抖动不该让"加载更多"永久消失）。
- **动态页切 UP 吞掉新选择**：`LoadSelectionAsync` 开头的 `if (Loading) return` 会把新选择的
  reset 直接挡掉，而上一次的结果又因"选择已变"被整批丢弃 ⇒ 右栏空着要再点一次。reset 改为
  不受该闸门限制（本来就用世代号作废旧请求）；游标 `_feedOffset`/`_upSpaceOffset` 改成
  "结果确认落到当前选择上"之后才提交，否则旧选择的游标会留给新选择。

### 播放器

- **「重试」是死路**：失败遮罩出现时 `PlaybackEndPolicy` 的预算恰好已经用尽，而重试路径不换片、
  不会清零 ⇒ 同位置再断一次立刻又回失败态。补 `ResetRecoveryBudgetForRetry()`；本地文件的重试
  以前落到 `LoadVideoAsync()`（第一行因 bvid 为空直接 return），改成重新 `LoadLocalFile`。
- `_videoStallRecoverAt` 登记在 `PerMediaStateFields` 却从不清零 ⇒ 换片后 30s 内的解码自愈被
  上一片吞掉；现在 `ResetForNewMedia`/`EnterReplayState`/重试都会清。
- `MpvEngine.SeekTo` 的 `Math.Clamp(ms, 0, length - 500)` 在时长 <500ms 时 `min > max` 会抛
  `ArgumentException`；补 `Math.Max(0, ...)`（与进度条那侧一致）。
- 删除 `PlayerMedia.StartMs` / `loadfile start=` / `ArmStartFallback`：它们在生产代码里**从未被赋值**
  （续播一直走起播后精确 seek），却让 `docs/architecture.md` 与单测都按"这是生效机制"描述，
  且兜底的线程池 seek 本身缺在途计数。文档同步改写为真实设计。

### 护栏

- 新增 `ApiSigningTests`：同一字典连签两次必须得到同一个 `w_rid`（本次修的那个 bug）。
- 新增 `SettingsPersistenceContractTests`：`AppSettings` ↔ `Snapshot()` ↔ `ApplySanitized` 三方字段核对。
  设置四处同步点里只有这一环一直是手维护的 79 个字段清单，漏一处就是重启后设置回默认且无编译错误；
  派生项（`AcrylicBackground` / `DisclaimerVersion` / `DisclaimerAccepted` / `LastSearchKind`）
  必须能在 `ApplySanitized` 里找到 `s.<name>` 的推导依据才能放行。
- 新增 `FileNameUtilTests` 用例：保留设备名、结尾点/空格、emoji 代理对截断。

### 同一轮审查的其余修复

- **滚动时字体发虚**（实机反馈 2026-12-09）：平滑滚动与中键自动滚动逐帧写的是**小数**滚动偏移，
  而 WPF 的 ClearType 只有字形落在整数设备像素上才能正确做子像素混合 ⇒ 滚动中整段文字发虚、
  停下（偏移落回整数）又清楚。新增 `Helpers/Ui/DevicePixels`，把写进 `ScrollViewer` 的偏移
  对齐到整设备像素（比例 = 系统 DPI × 软件缩放，用 `PointToScreen` 量、并与 `DpiScaleY × UiScale.Factor`
  交叉校验；**不能只用 `DpiScale`**，否则软件缩放 125% 时网格错 25%）。量化只作用于写入值，
  两级低通的轨迹不变；「滚到底」类路径（直播弹幕、私信、收藏夹选择器）用向下对齐，否则底部长期发虚。
  不选 `TextFormattingMode=Display` 是因为那会改字宽/断行，且图片、边框在小数偏移下仍会糊
  （2026-12-11 又加了个仅评论正文的 `BILIDESK_TEXT_DISPLAY=1` 实验开关，用于 A/B 验证这条判断）。

- **数值解析单点收口**：`GetInt`/`GetLong` 改成"先按整型取、取不到再按 double 截断"，并删掉重复的
  `GetIntSafe`/`GetLongSafe`（33 处调用点统一；`GetLongLoose` 与多处 `GetInt64()` 直取一并收口）。服务端把整数字段下发成小数时不再抛
  `Invalid format` —— 而列表解析外层只有一个大 try，一条坏数据就是整页丢失。
- **`has_more` 统一走 `GetFlag`**：全仓原有四套写法，只认布尔 `true` 的那四条链（私信历史 /
  收藏夹 / 订阅合集 / 转发列表）遇上数字 `1` 会静默停止翻页。
- `ApiClient.Videoshot` 的快照缓存加 200 条上限（进程级静态字典，长驻进程里原本只增不减）。
- `FileNameUtil`：保留设备名（`CON`/`NUL`/`COM1`…）加下划线前缀、裁掉结尾点与空格、
  截断不再切断 emoji 代理对；序号用到 999 后改为 Guid 后缀，不再返回一个**已存在**的路径（旧写法会覆盖用户文件）。
- `AtomicFile` 真正刷盘（`FileOptions.WriteThrough` + `Flush(true)`）：原注释承诺"不会留下半个文件"，
  但断电时旧实现仍可能得到 0 字节目标文件。
- 小窗拖动中关窗不再漏 `timeEndPeriod(1)`：单独记 `_miniDragPeriodHeld`，`OnClosed` 补调
  `StopMiniWindowDrag`（旧写法在 `StopAllTimers` 之后因字段非 null 而永远不会走到 `timeEndPeriod`）。
- 推荐流："加载更多"在跑时点刷新不再被入口哨兵静默吞掉，登记 `_recommendReloadPending`，
  由在跑的那次结束后补拉（与来源切换同一套机制）。

### 评论滚动发虚 / 崩溃（2026-12-11 实机反馈）

**第二轮实机结论（01:03–01:06，预发布 -3）**：7 次 FailFast 全部发生在**硬件渲染**下，且都在
`[Comments] start aid=…` 后 **5~6 秒**；伴随的那次"UI 冻结"其实就是这次致命排版本身，不是独立卡顿。
`BILIDESK_NO_COMMENT_RELEASE=1`（完全不释放离屏评论）**仍然崩溃** ⇒ 离屏释放这条链可以排除。
跑过一次软件渲染（`BILIDESK_FORCE_SOFTWARE_RENDER=1`，仅对该进程生效）之后，同一视频的
**硬件渲染**运行也不再崩 —— 说明"软件渲染"不是修复：更可能是图片/表情缓存暖起来后**时序**变了。
新的怀疑对象是**内联表情图片（`InlineUIContainer` + 异步 `Image`）与 emoji 字体回退**
（本仓 2026-11-04 就有一次 emoji + 变体选择符触发的 PTS FailFast）。

**第三轮：崩溃已不可复现（降级到 -2 也不崩），转向降低排版成本**。同一支视频实测
`p50 = 250ms / p95 = 5000ms`，单条评论正文在 50 秒会话里被重建最多 10 次（卡片在 ±2 屏
释放边界来回穿越）。这既是可感知的卡顿，也是 WPF PTS 竞态能踩中的环境：

- **释放加迟滞**：卡片必须在释放带外**连续** 300ms 才换模板/重建（`CommentCardParts.OutsideSince`）。
  来回滚动时边界抖动不再反复换装；停手后一直在带外的卡片照样会被放掉（等计时跑完也算"还有活"，
  定时器会继续复检）。
- **滚动中预取减半**：距上次滚动 <200ms 时，每轮预取上限从 4 张降到 2 张（每张卡 = 1 条正文 +
  最多 3 条楼中楼预览，全是 `RichTextBox + FlowDocument`）。

**顺带修掉一个诊断假阳性**：上一版一次"应用留在后台、机器睡眠"的会话里，冻结看门狗与
UI 延迟监控把"唤醒后迟到的一次采样"记成 5~46 秒的 UI 冻结，一晚刷出 520+ 条 —— 真实现场被淹没，
也差点把排查引向"应用卡死"。现在两条判据（`Services/Diagnostics/UiLivenessGate`）：
① 一个**可见且非最小化**的窗口都没有时不测；② 两轮采样间隔超过 3 倍视为进程被系统挂起，
重置基线而不计入统计。心跳行同时记"前台=是/否"，事后一眼能分辨。

### 已知问题

- 2026-12-11 02:30 / 02:31 两次**前台** 8 秒级 UI 卡顿（Follow 页、无操作标记、player-debug 无对应记录），
  未定位。同时段机器在跑上传/其它任务，不能排除系统争用。冻结/延迟统计已改成只在有可见窗口时采样、
  且把系统挂起剔除，后续若复现，看 `errors.txt` 的冻结报告能否命中新加的标记。
- WPF 文本引擎的历史缺陷族（`TextParaClient` 的 `Line length is out of sync` 等）仍可能在
  极端内容/时序下触发 FailFast；这类崩溃无法用托管异常处理，只能靠"减少排版抖动"降低概率
  （见上面的迟滞/预取/分页改动）。用于排查的环境变量（`BILIDESK_COMMENT_DEBUG` / `COMMENT_DUMP` /
  `NO_COMMENT_RELEASE` 等）保留在 `docs/development.md` 的开关表里。

为此新增三个 A/B 开关（默认全部保持现状）：
`BILIDESK_EMOJI_MODE=strip|joined`（剥修饰符 / 不切分，整段一个 Run）、
`BILIDESK_NO_EMOTE_IMAGES=1`（B 站表情当纯文字）、
`BILIDESK_COMMENT_DUMP=1`（每条评论把长度/表情数/@数/vs16/ZWJ/代理对写进 player-debug）。

- **评论离屏释放改成"停手后做"**：`UpdateCommentContentWindow` 原来在持续滚动时也每 120ms 收一次离屏内容，
  而评论卡是 `RichTextBox + FlowDocument` —— 每次释放/恢复都要换 `ContentTemplate` 或 `Blocks.Clear/Add` 重建文档。
  重建侧的 churn 会让 PTS 反复重排段落，与诊断报告里 `TextParaClient.RenderSimpleLines` 的
  `Line length is out of sync` FailFast 同族；发虚是否也来自这里**尚未证实**（上一版把滚动偏移对齐到整设备像素，
  实测在全部 DPI/缩放组合下都无效）。
  现在默认滚动中只释放一个小配额（每 120ms 合计 ≤4 张），停手 ≥600ms 后按满额排空（仍按 6ms 预算切片）；`BILIDESK_COMMENT_RELEASE_SCROLLING=1` 视为"一直空闲"（≈旧行为）。
- 诊断开关：`BILIDESK_COMMENT_DEBUG=1` 把每轮内容窗口的恢复/预取/释放结果写进 player-debug；
  `BILIDESK_NO_COMMENT_RELEASE=1` 完全关闭释放，用来判定崩溃是否来自这条链。
- 评论正文 `TextFormattingMode=Display` 实验开关 `BILIDESK_TEXT_DISPLAY=1`（默认仍为 Ideal），
  用于 A/B 判断"发虚"是字形亚像素定位还是滚动偏移。

## 1.9.3 · 2026-12-08

> 1.9.3 先以预发布（`-20261208-1` → `-20261209-1/2/3`）在用户机器上压测，本节即正式版包含的全部变更：
> 全量审查修复、亚克力吸顶胶囊、卸载、1 物理像素线宽，以及两轮实机问题（关窗 GC/日志、WPF 文本引擎 FailFast、评论列表卡顿）。

### 全量审查后的一轮修复（跨模块）

一次覆盖全部模块的审查（播放内核 / 服务 / API / MVVM / 窗口 / 页面 / Helpers）之后，按"项目最优而不是
最小 diff"修掉的问题。位于「播放生命周期」「持久化」「分页并发」三块。

**播放器窗口关不掉的回归（最严重）**：2026-11-29 为避免并发拆解加了重入闸
`if (Interlocked.Exchange(ref _teardownStarted, 1) != 0)`，但它把 `TeardownAndCloseAsync` 末尾
那次"真正关闭"的 `Close()` 也挡掉了 —— 窗口永远停在隐藏态，`OnClosed` 里的 `StopAllTimers`、
静态事件退订、焦点归还全部不执行，**每看一个视频泄漏一个窗口**。因为
`PlayerService` 会因 `IsClosing` 为 true 新建窗口，用户看到的只是内存持续上涨。修法：
`_teardownDone` 为真时短路跳过这道闸。

同一轮里播放内核的其它修正：

- `audio-add` 在线程池里阻塞时 `Dispose` 只等事件线程就 `mpv_terminate_destroy` —— 加在途计数，
  等不到就转后台销毁（与事件线程超时的处理同构）。
- mpv 的 `pause` 是全局属性、`loadfile` 不复位：暂停中重建 input 会出现"画面静止但 UI 显示播放中、
  点播放键没反应"。`FILE_LOADED` 一律回到播放态。
- 引擎事件统一走 `OnEngineEvent`：在**触发那一刻**记下 `_mediaEpoch` 再派发，顺带补上了
  `VideoStalled` / `AudioPtsResetDamaged` 两个漏落的代次闸（旧 input 的解码日志爆发会给新片触发自愈）。
- `FILE_LOADED` 时重置一次 `DecodeErrorPolicy`：换片瞬间队列里的旧日志不再算到新片头上。
- `mpv_initialize` 失败时销毁 `mpv_create` 拿到的句柄（反复换硬解模式重开会泄漏 client）。
- 直播切房间：取流 `await` 后补 `roomId`/`_liveConnectionGen` 校验，旧房间的响应不会覆盖新房间。
- UP 头像的归属闸改成 `_currentBvid`：原先用 `_mediaEpoch`，而本方法在 `PlayMedia`（换代次）
  **之前**调用，等于把自己的头像当过期结果丢掉。

**持久化**：`SettingsStore` 自己手写的那套"快照+合并写+版本作废+排空"整段删除，改用
`Helpers/AsyncFileWriter`。旧实现退出时的 `Flush()` 先作废在途写、再清空待写内容 ——
"改完设置立刻退出"会丢掉最后一次设置；这正是 `AsyncFileWriter` 注释里记录过的坑。
`SessionManager.Clear()` 的非原子写、`DownloadedVideoStore` 的"按文件存在清理"（会把搬过目录的
元数据全删光，与按文件名兜底自相矛盾；改为按条数淘汰）、`PlayerLog.Flush()` 在 UI 线程兜底写盘
一并修掉；退出时补 `DownloadedVideos.Flush()`。

**分页/账号并发**：收藏夹的批量移出/清空在多个 `await` 之间重读 `_currentFolderId`（切夹会删到
另一个夹，现改为快照 + 切夹中止 + 胶囊禁用）；私信"查看更早"不校验会话身份（旧会话历史会插进
新会话）；分区页切分区时旧页响应会串入新列表（加代次）；用户中心切 Tab 会让某个 Tab 的
"加载更多"闸永久关着（重载时统一清三个 `*LoadingMore`）；追番/表情缓存没有账号代次（换号后
TTL 内看到上一个账号的追番与大会员表情）。

**页面进入刷新**：页面常驻 `PageLayer`、`Loaded` 只发一次，`CachePage` / `HistoryPage` /
`FavoritesPage` / `WatchLaterPage` / `MinePage` 里"每次进来重拉"的注释与代码都失效了。统一改挂
`IsVisibleChanged`。

**其它清理**：`getDanmuInfo` 的"无签名兜底"不再复用被原地写过 `wts/w_rid` 的参数；关注状态判据
把 128（拉黑）算成已关注；`jump_url` 尾部的 `/` 没有被剥掉；DASH 重封装在"开头若干样本偏移为 0、
后面才出现非零"时 `ctts` 表前移（帧时间整体错位）；直播弹幕解压先解完再比大小（解压炸弹在比较前
就 OOM，改为分块累计）；诊断包只收 `BiliDesk-crash-*`（共享 `CrashDumps` 目录里有别的程序的转储）；
上传改用单例 `HttpClient`；`release` 工作流不再把用户输入的 tag 直接插值进 pwsh；
`PlayerWindowResetCoverageTests` 的字段正则补齐 `string?` / `volatile` / 一行多声明符
（此前这几类字段被静默跳过，守卫形同虚设）。

### 125% 缩放下的 1px 线宽：改成真正的 1 个物理像素

用户报"字体有些发虚，圆角也有些（发毛）"。文字那部分有两层原因：亚克力下 WPF 关闭 ClearType
（材质是半透明窗口，框架层面无法恢复），以及字号缩放的默认 110% 让小字号落到小数 DIP；
而**边缘/圆角发毛**是另一回事：主题里所有"1px 线"写的都是 `1 DIP`，在 125% 缩放下是 **1.25 个
设备像素**，WPF 只能画成"一行实 + 一行浅"的两行 —— 每张卡片、每个输入框、每条分割线都是这个效果。

- 新增 `HairlineThickness` / `HairlineTop` / `HairlineBottom` / `HairlineLeft` / `HairlineRight`
  五个 `Thickness` 资源（`Themes/Styles.xaml` 里是兜底值 1）。
- `FluentWindow.ApplyHairlineMetrics()` 在 `SourceInitialized` 与 `OnDpiChanged` 里按**窗口所在
  显示器的 DPI** 写入 `1 / scale`：100% → 1 DIP、125% → 0.8、150% → 0.667，都是**恰好 1 个
  设备像素**；窗口级资源让多屏不同 DPI 各自正确。
- 全仓 35 个 XAML、116 处"1 DIP 边框 / 0,0,0,1 分割线"改用这组资源；有意画粗的 `1.4` / `2` / `6`
  保持字面量。

### 连开连关播放器后卡顿/卡死：关窗不再压全量 GC，并补上诊断

用户报"连续多次打开、关闭视频后卡死"。诊断报告里有两处硬证据：一次 16 秒冻结与一次未恢复的
冻结都落在 UI 线程上，且**没有打任何标记**；进程私有内存从 371 MB 涨到 759 MB、线程数 45 → 89。

- **关窗路径里的全量回收改成带冷却/水位的空闲回收**：`OnClosed` 原来无条件调
  `MemoryTrim.RequestTrimAndRelease()`（阻塞式 gen2 + LOH 压缩 + `EmptyWorkingSet`）。
  用户连开十几个视频时，每关一个就压一次全量 GC，再叠加工作集被清空后每次点击的整页软缺页 ——
  表现就是越用越卡。改为 `RequestIdleRelease(windowVisible: false)`（60 秒冷却 + 180 MB 水位），
  同一次连关只会真收一两次。
- **关窗不再同步等日志落盘**：`PlayerLog.Flush()`（最多 2 秒，跑在 UI 线程上）改为
  `RequestFlushOnly()`；进程退出路径仍用 `Flush()`。
- **补诊断**（这轮冻结报告全是"未标记"）：
  - `DiagnosticsState` 标记覆盖"打开播放器窗口 / 关窗同步段 / 释放视频宿主 / 最终 Close / 关窗收尾"；
  - `MpvPlayer.Dispose` 在 player-debug 里记录事件线程等待、audioIdle 等待、总耗时与**当时进程线程数**；
  - UI 冻结看门狗每 60 秒写一行"心跳"（线程/句柄/工作集/私有/托管 + 当前 UI 操作），
    冻结报告里也加了句柄数 —— 下次卡死时能直接看出是原生资源没释放，还是锁/GC/渲染。

### 修复：反复开关视频后进程消失（WPF 文本引擎第二次 FailFast）

用户报"反复打开关闭几十个视频后卡死"。诊断报告里的崩溃转储与事件日志给出了真相：
不是卡死，是 **`Invariant.FailFast`** —— `TextParaClient.UpdateViewportSimpleLines` 在
`FlowDocumentView.ArrangeOverride` 里判定段落行与视口对不上（消息"不可恢复的系统错误"），
进程直接消失，所以看不到托管异常。与 #155 是同一族问题（那是改 `PagePadding`）。

这次的入口是**评论卡的恢复/释放**：`ScrollChanged` 由 WPF 在**布局过程中**触发，而恢复带
原来在 `ScrollChanged` 里**同步**换回 `ContentTemplate`（销毁/重建整棵卡片树）、同步
`Blocks.Clear()` / 重建文档 —— 等于在排版途中改文本树，PTS 已量好的行立刻失效。

- 恢复请求统一走 `RequestRestoreVisibleCommentCards()`，排到 `DispatcherPriority.DataBind`
  （早于下一帧 Render/布局，用户看不到"先空白后刷新"，但绝不在布局回调里改树）。
- `CommentText.ReleaseContent()` 的 `Blocks.Clear()` 与 `RestoreContent()` 的重建同样排到
  DataBind；期间若又恢复，清空自动跳过。
- 两个合并闸登记进 `PersistentFields`（`PlayerWindowResetCoverageTests` 守护）。

顺带确认：上一版对"关窗压全量 GC / UI 线程等日志"的修复生效了 —— 这次会话 49 次 mpv 销毁，
每次 78~109ms，进程线程数稳定在 55~59（上一版是 89 且持续上涨）。

### 评论列表：首屏分帧上屏、去掉滚动路径上的强制布局

30 条重评论（每项一个 `RichTextBox` + `FlowDocument`）一次性塞进列表时，整页排版实测 p95≈1.25s、
最坏累计 5s；滚动"恢复带兜底"还会在滚动回调里同步跑一整轮 `UpdateLayout()`，级联触发更多重排。

- 首屏先同步放 8 条把高度/滚动条撑起来，其余**每帧 `Background` 追加 8 条**；追加期间不判"到底"，
  完成后补一次自动补页与消息页定位；换片/换排序时作废未完成的追加（三个状态字段登记进
  `PerMediaStateFields`，覆盖度契约测试通过）。
- 删除 `RestoreVisibleCommentCardsNow` 里的 `sv.UpdateLayout()` 兜底：恢复已排在 DataBind（布局之后），
  坐标就是当前布局的结果；真漏了下一帧滚动事件会再来。
- **补漏**：`PlayerWindow.Detail.cs` 的 `ScrollChanged` 处理器仍在同步调用恢复（`RequestRestore...`
  之前的最后一处），改为走统一合并闸；面板尺寸变化后的恢复（`Fullscreen.cs`）同样统一。

### 评论列表：首屏分帧、补上漏改的同步恢复、追加期间的翻页闸

在"首屏分帧"落地后做了一轮独立复核（架构/竞态 + 全仓"布局期改文本树"巡查），修掉三处：

- `PlayerWindow.Detail.cs` 的 `ScrollChanged` 处理器仍**同步**调 `RestoreVisibleCommentCardsNow`
  （上一轮漏掉的最后一处最高频路径），改走 `RequestRestoreVisibleCommentCards()`；
  `Fullscreen.cs` 里面板尺寸变化后的恢复也统一到合并闸。
- 首屏分帧追加期间不让 `LoadMoreCommentsAsync` 发第二页：否则第二页会插到第一页剩余评论之前；
  `UpdateCommentMoreUi` 把"正在追加"也算作忙碌，不再闪"已经到底了"。
- `_pendingFocusRpid` 的定位在半截列表上会误判"首屏没命中"而去翻页，追加期间直接跳过，补完再定位。
- 跳滚后"一张都没恢复出来"的兜底从同步 `UpdateLayout` 改为**排到 Loaded 再扫一次**（不再在滚动回调里结算布局）。

### 卸载：程序没退出就卸载会留下半残目录

安装器原先没有任何"程序是否在运行"的检查。程序默认"关窗即收进托盘"（`CloseToTray` 默认 true），
用户以为已经退出、直接去卸载时：`BiliDesk.exe` / `libmpv-2.dll` 被占用删不掉，而安装目录里其它
文件已经删了 —— 留下一个半残目录，看起来就是"卸不干净"。

- `installer.iss` 增加 `AppMutex=Local\BiliDesk.SingleInstance.Mutex`（与应用 `SingleInstance`
  持有的 mutex 同名）：安装与卸载都会在动文件**之前**提示"请关闭程序"，不再静默删一半。
- `[UninstallRun]` 兜底 `taskkill /F /IM BiliDesk.exe`：用户点了 OK 却没真的退出托盘时，
  卸载前把进程结束掉（在删文件之前执行）。
- `[UninstallDelete]` 整体删掉 `{app}`：Inno 默认只删自己记录过的文件，运行期写进安装目录的
  东西会留下。
- 卸载时**可选**（默认「否」）删除 `%LOCALAPPDATA%\BiliDesk`、`BiliDesk-crash-*.dmp` 与
  `%TEMP%\player-debug.txt`：这些是用户数据，重装后还能用，不能默认清掉。


## 1.9.2 · 2026-12-07

> 下面第一段是**预发布 `v1.9.2-mpv-pre-20261207-1` 之后补的**，同样包含在本次正式版里；
> 其余内容与预发布一致。

### 换片重置的自检从"Debug 日志"升级为"CI 契约测试"

`PlayerWindow.VerifyResetCoverage()` 是 `[Conditional("DEBUG")]`，Release、CI、用户机器上都不执行，
只在开发机开 Debug 跑播放器时往 errors.txt 写一行。所以它已经失效很久了：攒下 **15 个**私有状态字段
既没登记为「每片需清」也没登记为「跨片保持」，护栏等于不存在。

- 15 个字段逐个核过实现后归类：11 个跨片（闸门 / 窗口宽度派生 / 单调代次 / 拆机闸 / 最大化记忆），
  4 个每片（mpv 缓冲三件套 + 弹幕重绘的媒体时钟锚点），后者在 `ResetForNewMedia` 里补了清零。
- 新增 `BiliDesk.Tests/PlayerWindowResetCoverageTests.cs`：读源码文本复核同一件事，**CI 每次编译都跑**。
  测试工程不碰 WPF 类型（沿用 csproj 的约定），因此用文本解析而不是反射。
- 顺带发现但**未处理**：`PerMediaStateFields` 里有 68 个字段在本文件的重置链里从未被清过
  （多数由 `UpdateUiFromDetail` / `Actions.cs` 的响应覆盖，个别可能真的会串）。这需要逐个人工判断
  "是被响应掩盖还是真漏"，不适合机械改，留作单独一轮。

### SponsorBlock：删除的是实现，不是功能

社区标注原数据源已停运，但这类能力以后可能换一个数据源或由别的分支实现。`docs/maintenance.md`
补了处理方式：旧 hunk 仍然丢弃，但真要恢复时按**新功能**做（新协议/新隐私评估），
旧实现以 `d19ea77^` 为参考而不是 revert。

### 修复：评论区闪退（WPF 文本引擎 FailFast，上游 issue #155/#157/#158）

`CommentText` / `LinkText` / `MessageText` 里有一套「监听 `FlowDocument.PagePadding`，
一变回 5 就当场拨回 0」。WPF 的 `FlowDocumentView` 在**一次排版过程中**把 PagePadding
设成 `(5,0,5,0)`，监听在同一趟排版里又改回 0 —— 字宽变化、换行点跟着变，而 PTS 已按旧宽度
格式化过每一行；渲染时 `TextParaClient` 断言 `line.SafeLength == dcpLim - dcpFirst` 失败，
抛 `MS.Internal.Invariant.FailFast`。FailFast 不可 catch，**进程直接消失**，
errors.txt 与崩溃转储里都看不到托管栈。只有换行点恰好落在 5px 边界附近的评论才崩，
所以表现为"部分评论区闪退"。

- `PagePadding` 从一开始就写成文档视图要的值 `(5,0,5,0)`，排版阶段**零变更**；
  代价是正文左右各多 5px 内边距。
- `Unloaded` 不再同步 `Blocks.Clear()`（模板切换时那也是在布局过程中改文本树），
  改排到渲染之后；`OnCommentChanged` / `OnLoaded` 改排到 `DispatcherPriority.DataBind`
  （高于 Render，既赶在下一帧前改好文档，又绝不在排版中改）。
- `RichTextBuilder` 的 emoji 判据补齐 **BMP 区**（❤ ✨ ✅ ⭐ ⚡ 等，不带 U+FE0F）：
  旧判据把它们当普通文字走 WPF 自动字体回退，同样命中 FailFast。
  链接与 @提及的文字也改走 `AppendInlines`（昵称里带 emoji 很常见）。

### 修复：崩溃转储一个都写不出来

旧的进程内 VEH + `MiniDumpWriteDump` 有两个硬伤：① 只要 VEH 装着，任何
`Environment.FailFast`（WPF 的 Invariant.FailFast 最终就是它）都会被 CLR 变成
`Invalid Program: attempted to call a UnmanagedCallersOnly method`，退出码从 0x80131623
变成 0x80131506；② FailFast 走 FailFast 通道，VEH 里的 C# 根本执行不到。

- 改用 .NET 运行时自带的 **createdump**：在**进程启动前**注入 `DOTNET_DbgEnableMiniDump`
  等环境变量。开关打开后，下次启动由 `TryRelaunchForCrashDump` 带环境变量重新拉起自己
  （`SingleInstance.ReleaseForRelaunch` 先放锁，`BILIDESK_DUMP_BOOTSTRAPPED` 防递归）。
- 设置页明确区分「本进程已生效 / 重启后生效」；WER 的 LocalDumps 继续保留作兜底。

### 新增：楼中楼 UP 主标识、@提及可点击

- 楼中楼前缀不再拼 `" [UP]"` 纯文字（它与昵称同色同字号，看着只是昵称的一部分），
  改在昵称与冒号之间内联画粉色小方块（#FB7299，与列表页 UpBadgeStyle 同款）。
- 评论 `content.members[]` → `CommentItem.MentionMids`（昵称→mid）；
  `MentionParser.SplitByMembers` 按准确昵称切分（通用扫描在中文里会把后文吞进昵称）；
  正文里的 @昵称 变成可点链接，跳对方主页。取不到 members 时保持原来的"只染色"。

### 移除：SponsorBlock 跳过赞助片段

公共标注服务（bsbsb.top）已停止运营，这条链路只会白等一次网络请求，并且持续把每条视频的
BV 号发给第三方。整个功能（服务、模型、设置项、进度条色块、撤回提示条）一并删除；
`PlayerWindow.Sponsor.cs` 里的 Toast 段抽成 `PlayerWindow.Toast.cs` 保留。

> 这是删除**当前实现**，不是否决这个功能。社区标注以后完全可能换一个数据源、或由别的分支
> 给出新的客户端实现；届时按新功能重做，旧代码在 `d19ea77^` 里可查（处理方式见
> [`docs/maintenance.md`](docs/maintenance.md#cherry-pick-上游提交后的检查)）。

### 修复：直播断流被当成「已播完」（移植上游 issue #146）

B 站直播是一条长时间 FLV 长连接。断流 / CDN 节点轮换 / 转播切源都会让播放引擎发一次
EOF，而这一场其实还在继续。旧代码在 `PlaybackEndPolicy` 里把 `isLive` 直接判成 `Finished`，
于是画面还在播、弹幕还在滚，界面却盖上了「已播完 + 重播」。

- `PlaybackEndPolicy` 新增 `ReconnectLive`：直播 EOF 先重连，预算 3 次用完才失败，
  **直播永远不会返回 `Finished`**。没有可用地址时直接失败，不退化成「播完」。
- 新增 `PlayerWindow.LiveReconnect`：重取 playurl → Stop → 重新起播，**不动弹幕 WS**
  （断流时弹幕连接往往还活着，重连 WS 反而丢消息）。房间确实下播时显示「直播已结束」。
- mpv 上直播断流常常以 `end-file error` 而不是 `eof-reached` 收场（CDN 直接掐连接 / TLS 断开），
  那条路走的是 `EncounteredError`，所以两条入口都分流到直播重连。
- `ResetForNewMedia` / `LoadLiveAsync` / 切换清晰度都会复位重连预算并 `++_liveConnectionGen`，
  让还挂在 `await` 里的旧重连任务作废；稳定播放 30s 后预算回满（防"连上就断"的死循环）。

### 修复：直播断流重连总是撞回同一条 CDN 线路

`getRoomPlayInfo` 的每个 codec 下都有一组 `url_info`（主线路 + 备用 CDN），而 `PickLiveUrl`
只取 `url_info[0]` —— 一条线路劣化时重连后**还是取同一条**，于是"反复断流"变成死循环。

- `ApiClient.GetLivePlayUrlAsync` 增加第 6 个返回值 `urls`：同一档位下的全部候选线路。
- 新增 `Helpers/LiveUrlRotation`（纯逻辑 + 单测）：断流重连优先挑 **host 不同**的那条，
  全都同 host 时退化成单纯轮换。
- `BufferPolicy` 增加直播专用缓存档：自动 3s / 手动保底 2s，夹取 1000~10000。
  与点播分开是因为直播不进卡顿检测（`StallBoostMs` 恒为 0），原来它的缓冲永远不会自适应。
  同一条 host 在 5 分钟内断流 2 次后，之后的新 input 前向缓存加深 1s。

### 修复：长时观看的稳定性（移植上游 `86b6c46` 的可适用部分）

长时间看视频/直播才会暴露的"跑久了就出问题"的缺陷，一次性加固。

**直播弹幕**

- 新增 `Helpers/LiveDanmakuReconnectPolicy`：重连预算在稳定存活 60s 后**回满**。
  原来 `attempt` 只增不减，一场几小时的直播累计断线 3 次弹幕就永久停了。
- `LiveDanmakuService` 增加接收侧 **75s 活性超时**：TCP 半开（拔网线 / NAT 老化 / 静默丢包）时
  `ReceiveAsync` 会永久挂起，心跳照发却不重连，表现就是"弹幕看着看着再也不动了"。
  每收到一帧都续期（用同一个 CTS 反复 `CancelAfter`，不每包 new 一个）。
- `op=3` 心跳回执显式处理 —— 安静房间只有它会来，续期靠"收包"判定。
- 断连/硬失败给出可见提示 + 「重连」按钮：原来只处理 `NeedLogin`，
  `Disconnected` / `Failed` 被完全忽略。重连走新建 service ⇒ 预算天然归零。

**长视频弹幕**

- 新增 `Helpers/DanmakuQuota`：上限随时长放宽（30 分钟后每段 +500，封顶 2 万）
  \+ 按段均分配额 + 段内等间隔抽样。原来合并后从前往后填满 6000 就 `break`，
  几小时的长视频后半段一条弹幕都没有。

**播放期内存**

- 新增 `Helpers/MemoryTrimPolicy`：256MB 涨幅 + 5 分钟冷却的闸门。
- `MemoryTrim.RequestPlaybackTrim`：非阻塞后台回收，**不**交还工作集、**不**压缩 LOH
  （那两件事会停 UI 上百毫秒，播放中就是一次卡顿）。
- `MainWindow` 两条空闲回收路径改成"正在播放 → 走温和路径"而不是直接 `return`：
  原来长时播放完全不回收，封面位图/弹幕列表/评论树只涨不落。

**未移植**：上游的「软解可恢复」（`SoftwareDecodeFallbackPolicy`）—— 本分支没有
"强制软解"状态，mpv 的 `hwdec=auto` 自己就会回退。

### 新增：信息栏「N 人正在看」（移植上游 `09d82de`）

- 新增 `Helpers/OnlineViewerPolicy`（纯逻辑 + 单测）：服务端关闭展示 / 字段为空 / 数值非正
  一律不显示；纯数字复用 `FormatCount` 的万/亿；服务端已带单位时原样保留。
- 新增 `Services/Api/ApiClient.Online.cs`：`/x/player/online/total`，
  `ts = ceil(unix秒/30)` 与网页端同一个统计窗口。
- 每 30 秒轮询一次，进视频立即首拉；`await` 前后各取一次 bvid/cid 快照防串台；
  接口失败保留上一次数字（避免闪烁）；直播 / 本地 / 无 cid 停表隐藏。

### 修复 / 打磨：最大化关闭键热区、更新公告、进度条预览气泡

- `836afa0`：最大化时顶栏贴住工作区上/右沿（主窗口撤掉 4px 边距，播放器顶栏撤掉右内边距），
  关闭键去掉圆角并吃满顶栏高度 —— 鼠标甩到屏幕右上角就能点到关闭。
- `9f40b75`：`ReleaseNotes.Clean` 去掉「### 下载 / **下载**」截断逻辑，只保留去重复版本标题
  与尾部空行/分隔线 —— 公告正文里出现名为「下载」的功能分组时不会把后面的内容一起吞掉。
- `a98ac57`：进度条预览气泡重绘 —— 缩略图 160×90 → 192×108，时间读数压在画面底部居中的
  深色胶囊里，去掉深色底板；没有预览能力时退回「时间胶囊 + 章节胶囊」形态。
  顺手修三个圆角漏洞（`Border.CornerRadius` + `ClipToBounds` 只做矩形裁剪）。

### 新增：搜索页类别与排序合并、吸顶胶囊投影、底部加载卡片、历史换片滚动保持

- `5c48893`：类别胶囊与「综合排序 / 最新发布」合并到左上角同一行，排序默认收起成一颗与
  胶囊等高的圆钮（新增 `Views/Controls/TabSortBox`）。展开后若右缘会压到搜索框，把搜索框
  整个藏起来，收起后原样放回；不重叠就不藏。
- `5c0b9da`：设置/收藏/历史/搜索页的吸顶胶囊加一层柔和投影（`CapsuleShadowEffect` /
  `CapsuleShadowLayerStyle`）。投影挂在**空的投影底层**上 —— 挂到装文字的 Border 上会把
  整棵子树栅格化导致文字发糊。
- `f5f4c30`：新增 `Views/Controls/BottomLoadingCard`，把「加载中…」从滚动流里挪到固定吸附
  内容区底部，首页/搜索/历史/稍后再看共用；历史换片用 `PlayerInfoScrollRestorePolicy` +
  `PlayerWindow.InfoScroll` 占住旧 extent，修「切历史后快速下滑、又弹回原位置」。
- `951b814`：单个 UP 的卡片墙改走空间投稿分页（综合动态只覆盖近期发过动态的投稿，
  只发过图文/直播的 UP 会漏掉大量已投稿视频）。
- `c70a499`：修最大化后自动隐藏任务栏无法贴边弹出 —— 最大化矩形宽高各减 1 物理像素，
  打破 Windows 的「客户区盖满显示器 = 全屏」判定（`SHQueryUserNotificationState`）。

### 新增：播放器窗口置顶、打开视频默认显示评论

- `ae96abe`：顶栏加「窗口置顶」图钉（快捷键 `T`）。`ApplyTopmost()` 是 `Topmost` 的唯一
  落点 —— 小窗与置顶是两个来源，退出小窗不能把用户自己开的置顶抹掉。不落盘，只活在本次窗口。
- `e887960`：新增设置「打开视频时显示评论」（默认关）。只在**换了稿件**时套一次默认标签，
  同一稿件切分 P / 重试保留用户手选的标签。

### 新增：评论弹出式图文卡片、互动消息直达评论、私信分享卡片

- `ea69e87`：评论操作行加「在卡片中查看」，把单条评论当图文动态精读（独立顶层窗口覆盖播放器，
  遮罩能完整压住画面）。赞/踩/删复用播放器既有实现，与右栏双向同步。
- `cfe3d58`：消息页「回复我的 / @我的 / 收到的赞」点击直接用评论卡片展示对应评论；
  新增 `GetCommentsAsync(seekRpid:)` + `PlayVideoAndFocusComment` 定位并高亮目标评论。
- `df6ac0e` / `3c48d9c`：图文类评论的「打开出处」改为应用内动态详情卡片；
  动态 id **优先**从 `/opus/` 等地址取（图文挂专栏时 `subject_id` 是专栏 cv 号，
  拿它请求详情必然失败）；同时修最大化后卡片错位（用客户区屏幕坐标而不是 `Left/Top`）。
- `64373a2`：私信里的分享/视频推送消息解析成可点击卡片（`Helpers/MsgShareParser`）。

### 新增：离线缓存页封面与中断下载

- `10698de`：`Services/DownloadedVideoStore` 记录封面/BV 号/清晰度/时长；`Job` 增加
  `Token` / `Cancel` / `Phase` / `Ratio`；`VideoDownloader` 全程走取消令牌，
  `OperationCanceledException` 分支清理 `.part` 并提示「已取消下载」。
- `18229fe`：右上角下载提示加「终止」按钮 —— 只让按钮参与命中测试，底板与文字仍穿透。

### 新增：字号与行距可调

- 新增「字体大小」（85%–140%，默认 110%）与「行距」（85%–150%，默认 100%）两个设置。
  它们只放大**文字**（字号 + 行距），控件、间距、图片不动 —— 与「软件缩放」是两件事：
  那个是整窗按比例放大，一屏条目数会变少。
- 生效机制是运行时令牌字典：XAML 里字号写 `{DynamicResource FsN}`、行距写 `{DynamicResource LhN}`、
  多行限高写 `{DynamicResource MhNxK}`，改设置只改字典里的 Double，所有引用自动重新解析。
  不遍历可视树，未创建的窗口（播放器/各种对话框）也天然是新字号。
- 覆盖 47 个 XAML 文件的 590 处字号字面量、82 处缺行高的换行文本、16 处写死像素的限高。
  图标字体**不参与**缩放（字形按方块尺寸设计，放大会顶出容器）。
- 代码 new 出来的文字（发布说明正文、动态图集「+N」、下载窗清晰度行）改走
  `UiTextScale.BindFontSize`；三处只读富文本框（评论/私信/简介）把行距绑到 `FlowDocument`
  上 —— `RichTextBox` 没有 `LineHeight` 依赖属性，XAML 令牌完全覆盖不到它们。

### 仓库整理：分支改名 `mpv-core`，清掉无产物引用的分支与 tag

- 分支 `restructure-mpv-core` → **`mpv-core`**（GitHub 侧 API 重命名，默认分支自动跟随）。
  "restructure" 说的是 2026-11 那次一次性重构，早就做完了；留在名字里只会让 clone 命令
  看起来像在说一件没做完的事。
- 删掉 3 个功能分支（`feat/update-mirror`、`feat/update-mirror-upstream`、
  `fix/comment-composer-chevron-icons`）—— 提交都已在 `mpv-core` 或上游 `main` 里。
- 删掉 32 个没有对应 Release 的 tag（`v1.2.x`~`v1.8.1` 的历史版本号、
  以及被 `-4`/`-5` 取代的 `v1.9.1-mpv-pre-20261206`/`-2`/`-3`）。
  删除前逐个校验过：每个 tag 的提交都还能从 `mpv-core` 或上游 `main` 到达，零信息损失。
  剩下的 7 个 tag 与 7 个 Release 一一对应。
- 清理判据写进 `docs/maintenance.md`：分支只留发行线与上游镜像，tag 只留有 Release 的；
  顺序必须是"先确认没 Release，再删 tag"。

### 修复：外挂音轨时间戳错乱导致 HEVC 解码报错爆发

实机两处（02:05:37、15:04:12）HEVC `Could not find ref with POC` 爆发的真正成因不是 CDN 坏流：
外挂音轨吐出一个跨过 seek 点的陈旧包，mpv 在 |Δpts| ≥ 5s 时 `reset_playback_state()`——
它把**视频解码器一起重置**却不重新定位解复用器。对应 mpv 未决 issue #14729。

- 处理改为**原地重 seek**（mpv 的 seek 会同时 seek 主 demuxer 和外挂音轨），
  比重建 input 便宜一个数量级，也不产生新的 TLS 连接与 audio-add 无声窗口。
- 重置本身只打开 1.5s 宽限窗，窗内出现解码报错才动手：无害的重置不白跳一次卡顿。
- 同一批爆发只重 seek 一次；30s 内 2 次仍压不住就升级成重建，杜绝无限循环。
- 只认 `Reset playback due to audio timestamp reset`，不认 `Invalid audio PTS`
  （后者 |Δpts| > 0.1s 就打，是正常的重新锚定）。

### 文档与仓库结构

- 新增 `AGENTS.md`（项目约定）、`docs/architecture.md`（模块地图与播放内核数据流）、
  `docs/development.md`（构建 / 调试 / 实机验证清单 / 发布）、本文件。
- `docs/libmpv-build.md` 的参考版本表更新，并说明"以发布 provenance 为准"。
- `build-release` 工作流拆出 `app_version` / `notes` 两个输入，修掉"程序版本 = tag"的错话。

### 构建：发版一律用最新稳定版 libmpv

原先取包逻辑写在 `build-package.yml` 里，本地 `发布.ps1` 只有一条写死的 DLL 哈希
（对应 2026-11-11 那次构建）。结果是"发版用什么内核"被拆成两处维护：本地必须手工先放对
DLL，CI 每次换新构建又要把脚本里的常量改写一遍。

现在只有一个入口 `.github/scripts/fetch-libmpv.ps1`：读 `/releases/latest`（并显式断言
prerelease / draft 为假）→ 只认 `mpv-dev-x86_64-v3-*` → 用 asset digest 校验归档 →
解出 DLL 后**核对内嵌 mpv commit 与包名一致** → 写 `libmpv-provenance.json`。
`发布.ps1` 默认调它（`-SkipLibMpvFetch` 只给离线/自制构建留口子），
不再持有任何写死的哈希；CI 也调同一个脚本，并在取过之后用 `-SkipLibMpvFetch` 跑发布。

顺手修掉三个只在 Windows PowerShell 5.1 上才暴露的坑（CI 的 `Publish payload` 用
`powershell.exe` 而不是 `pwsh`）：

- 含中文的 `.ps1` 没有 UTF-8 BOM → 5.1 按 CP1252 解码，中文标点的字节（0x91~0x94）
  被当成 ‘’“” 智能引号，整份脚本括号配平崩掉；
- `[ordered]@{ key = if(...) {...} }` 在 5.1 是语法错误；
- 5.1 默认 TLS 协商可能仍是 1.0，GitHub 只收 1.2+。

这三条都写进了 `LibMpvReleaseTests`（含"非 ASCII 的 ps1 必须有 BOM"），
并把 CI 取包那步改成 `shell: powershell`，让本地发版那条路径真正被测到。

当前取到的版本（已实测核对）：release `20261204`、
`mpv v0.42.0-248-g97f1d5071` / `FFmpeg N-129488-g2c28a8c9a`，
归档 sha256 `f38a78df…0eadcec`，DLL sha256 `3457554d…b38ae48`。

### 目录重排（纯移动，零逻辑改动）

判据只有一条：**能不能脱离 WPF 单测**。子目录只服务于"人找文件"，命名空间一律不动
（XAML 里 31 处 `clr-namespace:BiliDesk.Helpers` 映射，改命名空间要同步改 XAML，
并让上游 cherry-pick 大面积冲突）。

| 原来 | 现在 |
| --- | --- |
| `Helpers/`（116 个平铺） | `Helpers/` 73 个纯逻辑 + `Helpers/Ui/` 41 个 WPF 行为 + `Helpers/Interop/` 4 个 P/Invoke |
| `Utils/`（2 文件孤岛，独立命名空间） | 并入 `Helpers/`（`UrlParser` / `LinkParser`） |
| `Services/ApiClient.*` 散在 45 个服务里 | `Services/Api/`（22 个分部） |
| 日志/诊断 6 个文件平铺 | `Services/Diagnostics/` |
| 根目录 9 个 `MainWindow.*` | `Views/Windows/Main/`（根目录只剩 `App`） |
| `Views/Windows/PlayerWindow.*` | `Views/Windows/Player/` |
| `Views/FluentWindow.cs` | `Views/Windows/FluentWindow.cs` |

同时拆掉几个"杂项桶"文件：`Models/MiscModels.cs`（9 个不相干的类型）、
`Models/FavoriteAndMessageModels.cs`（收藏夹 + 私信）、`VideoModels.cs` 里的合集与 DASH 描述、
寄生在 `ApiClient.Download.cs` 末尾的 `StringExtensions`。

三个超大的 `PlayerWindow` 分部按职责拆开（成员名前后逐一核对，无丢失无重复）：

- `Loading.cs` 2264 → `Loading`(839) / `Detail`(542) / `Reset`(671) / `Live`(188) / `LocalFile`(169)
- `Danmaku.cs` 1820 → `Danmaku`(1266) / `VideoInput`(541) / `Cache`(75)

顺带清掉 `SeekTo` 里三个**方法体逐字节相同**的分支（"片源可靠 / DASH 短跳 / DASH 长跳"），
以及只服务于它们、在发起侧从未起作用的 `SeekSingleMaxMs`。真正的分叉在看门狗，那部分未动。

## 1.9.1-mpv-pre-20261206-4 · 2026-12-06（已并入 1.9.2）

- **画面冻结自愈第一次真正生效**：`DecodeErrorPolicy` 补齐 HEVC 断流的三条报错文案
  （`Could not find ref with POC` / `Error constructing the frame RPS` /
  `Skipping invalid undecodable NALU`），旧名单一条都没有。
- **日志折叠**：`MpvLogDeduper` 按"消息 + 5s 时间窗"折叠，每 20 条补一次汇总。
  旧实现只折叠**连续相同**的消息，对"三条循环刷屏"完全无效（实机 120 条 → 31 条 + 4 条汇总）。
- **网络层**：强制 `curl-http-version=1.1`（HTTP/2 framing 错误 58 次伴随卡顿与 A/V 失步），
  点播加 `curl-max-request-size=32MiB` 拆长连接。
- **hwdec 上报时机**：改到第一次 `playback-restart`（`FILE_LOADED` 时 `hwdec-current` 还是空串）。

## 1.9.1-mpv-pre-20261206-3 · 2026-12-06（已并入 1.9.2）

- **回退 `audio-files=`**：带查询串/逗号的音轨 URL 会让 `loadfile` 的 options 解析器报
  `Expected '=' and a value`，整条命令失败。恢复为 `FILE_LOADED` 后的 `audio-add`
  （保留 load serial 防串片与自带音轨检测）。
- **`errors.txt` 不再暴涨**：冻结诊断 / 启动诊断绕过轮转直接写盘，把带事件快照的报告
  反复追加到 16MB。统一走 `App.AppendWithRotation`（>1MB 轮转，历史 >4MB 只留最后 1MB）。

## 2026-12-06 同日多批（未单独发版，已并入 1.9.2）

### 播放正确性

- **`seek` 参数修正**：mpv 的签名是 `seek <target> [<flags>]`，多个 flag 必须合成单个 token
  （`absolute+exact`）。旧代码传了 3 个参数，`set_node_arg` 返回 `MPV_ERROR_INVALID_PARAMETER`，
  命令**完全不执行**，而调用方不检查返回值——所有 seek（拖进度条、方向键、续播、
  卡顿自愈）都是静默 no-op。
- **`start` 走 `loadfile` 第 4 参**：`file-local-options/*` 在没有文件加载时写入会报错并
  静默回落成全局，导致 `start` 成为跨片残留。
- **DASH 音轨串片**：单字段 `_pendingAudioUrl` 改为按 load 顺序的 `(audio, serial)` 队列，
  serial 不匹配直接丢弃——快速连续换片不再"A 的音轨挂到 B 上"。
- **`keep-open` 原生化 EOF**：`keep-open=yes + keep-open-pause=yes` 停在最后一帧，
  替代 VLC 时代的 EOF 黑层；`eof-reached` 只在当前文件 `FILE_LOADED` 之后才接受。
- **本地文件延迟起播**：`SurfaceHandle == 0` 时挂起 media，等 `SurfaceReady` 再创建 mpv，
  避免 `wid=0` 弹出独立窗口。

### 取流

- **`fnval` 与音频偏好解耦**：`BuildFnval` 开 → 4048、关 → 3792；4K/HDR/杜比视界/8K/AV1
  视频位始终保留，只有杜比/无损音频位跟随偏好。此前关掉高音质会连带丢 4K 等流位。
- **硬解矩阵修正**：删除 `HwdecMode.D3D12`（mpv 无官方 d3d12 hwdec），
  Vulkan 补 `gpu-context=winvk`，NVDEC 走 `vo=gpu-next` + Vulkan；
  UI 改为显式 `(Label, Mode)` 映射，不再依赖"下标 = 枚举值"。

### 缓冲

- **缓冲分档真正生效**：只设 `demuxer-readahead-secs` 会被 `cache=yes` 的默认高 `cache-secs`
  覆盖，实际由固定 32MiB 决定。改为 `PlaybackBufferPlan` 同时写
  `cache-secs` / `demuxer-max-bytes` / `demuxer-max-back-bytes`：
  VOD 64/64 MiB、直播 32/0、听视频 16/16、短片 16/16。

### 流畅度

- **24fps 平滑播放**（`SmoothMotion`，默认开）：VOD 用 `video-sync=display-resample` + 插帧，
  直播退回 `video-sync=audio` 避免引入延迟；每次 Load 重写，防上一条残留。
- **弹幕节流**：`CompositionTarget.Rendering` 加 13ms 墙钟下限，144/240Hz 屏从逐帧更新
  降到约 72Hz。

### 可靠性

- **`PlayerLog` 异步化**：`Write` 只进内存缓冲，后台按 16KB / 1s 批量落盘，
  mpv 事件线程与 UI 线程不再同步写盘。
- **`Dispose` 不泄漏**：二次 `quit` + 更长等待，事件线程仍未退出时转后台，
  等它退出后再 `terminate_destroy`。
- **seek 事件化**：新增 `MPV_EVENT_SEEK` 转发，`playback-restart` 且位置贴近目标时提前确认落地；
  初始文件加载没有 `EventSeek`，不会误伤续播。
- **缓存感知卡顿自愈**：`cache-buffering-state` 在涨就不累计冻结时间、不消耗重建预算；
  正常缓冲不再被记成线路卡顿。
- **每条 input 重置解码自愈状态**：`paused-for-cache` 期间不累计冻结窗口。

### 清理

- 删除 VLC `start-time` 死分支（`StartTimeLocatePolicy` 及测试、`_startTimeRebuildRetried` 等），
  净删约 333 行——`RebuildMediaAndSeek` 强制 `startTimeLocate=false` 后这些分支恒不命中。
