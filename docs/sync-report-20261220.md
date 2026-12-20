# 本轮上游同步与实机验证报告（2026-12-20）

基线：`mpv-core` = `ea05870`（12-19 同步批次之后）
上游参考：`ABING1111/BiliDesk@main` = `657e188`（12-19 晚）
本分支现状：`07d5d62` 起包含第二轮实机修复（见 §六；安装包基于修复后的新提交构建）

## 一、本分支已落地的同步（4 个提交）

| 提交 | 来源 | 内容 |
| --- | --- | --- |
| `617620c` | 上游 `496d330` | **无痕浏览模式 + 本机评论记录**。无痕入口在「我的 → 我的收藏」标题行，支持仅本次/保存为永久；搜索不带身份 Cookie、不上报观看/阅读记录、不写本机播放进度与搜索历史，主动操作照常。评论记录保存自己发表成功的评论/回复，支持打开来源、删除记录、清空；设置 → 数据管理新增「记录评论」开关（默认开） |
| `6e84a77` | 上游 `657e188` | **评论详情下划线修复 + 首页标签按压回弹**。抽出 `Helpers/TabPressFeedback.cs` 供播放器简介/评论 tab 与首页分段标签共用；评论详情态数量徽标改为 `Visibility.Collapsed`（不再仅压透明度），返回列表恢复；`_hasCommentCount` 已登记进 `PlayerWindow.Reset` 字段自检名单 |
| `aab9531` | 上游 `016b18c` | **播放器主题改名迁位 + 顶栏太阳/月亮切换**。设置项「控制栏配色」（播放页）→「播放器主题」（通用 → 外观），下拉首项改「跟随应用主题」；播放器顶栏「铺满窗口」右侧新增太阳/月亮按钮（显式 Light/Dark），与设置页读写同一配置；修复 `ThemeService.SetImageViewerTheme` 中误挂的 `PlayerChromeChanged` 调用 |
| `416f0ee` | 上游 `543f9ec` | **控制栏收起时的底部进度线 + 章节刻度增强**。控制栏自动收起后视频区下沿显示细进度线（随心跳 500ms 匀速补间，不接管鼠标；聆听态/播完页/直播退场）；章节刻度改「5×12 深色底衬 + 3×12 AccentBrush 芯」，落点规则抽到 `Helpers/ProgressMarkLayout.cs`，进度条与底部进度线共用 |
| `07d5d62` | CI 修复 | 修复 `ea05870` 留下的两处 RED：`DanmakuXml.Write` 补上时间与模式之间的逗号（此前写出后无法解析）；`UiTextScale` 登记文章页用到的 `Fs260/Fs300` 与 `Lh400`（行高基准 40/47） |

### 适配说明（本分支与上游差异）

- 本分支源码平铺，上游 `BiliDesk/...` 路径已按本分支结构落位（`Services/Api/ApiClient.*.cs`、`SettingsStore` 拆分 partial、`Views/Windows/Player/PlayerWindow.*.cs`、`Views/Windows/Main/MainWindow.*.cs` 等）。
- 543f9ec 中上游引擎引用为 `_mpv` / `EngineIsPlaying` / `EngineLengthMs` / `EngineRate`，本分支已适配为 `_engine`（`MpvEngineHost` 的 `Length` / `IsPlaying` / `Rate`）。
- 016b18c 中上游的 `PlayerWindow.OnPlayerChromeChanged` 只在设置页操作时触发；本分支额外在 `PlayerWindow.Ctor` 订阅了 `ThemeChanged` 并在 `OnClosed` 退订，保证「跟随应用主题」时应用主题变化也能同步太阳/月亮图标。

## 二、未做项

- ~~上游 `549aaab` 右侧信息栏重排未移植~~ → **已完成移植（见 §七，待 Windows 实机复测）**。
- 上游 `8d51515`（BufferPolicy 缓存映射）、`a27ee2c`（MediaStats 清理）、`6b17a0d`（软解线程封顶）、`ab80736`/`fe32928`（音轨重选）或本分支已自有一版或属 LibVLC 专属；未整块搬。
- 上游 `PlaybackCacheService` 本地回放缓存等大模块未纳入本轮。

## 三、回馈上游的本地分支（未 push）

基于 `origin/main`（`657e188`）的本地分支 `upstream-sync-20261220`，2 个提交：

- `5728766` `fix(download)`: `DanmakuXml` 字号字段 1 → 25，修正写出的字段顺序与解析时第 2/3 位（模式/字号）读反；补测试。
- `4edf7c6` `fix(player)`: `MpvOptionsBuilder` 硬化——`curl-http-version=1.1`、`curl-max-request-size=32MiB`、`stream-lavf-o` 断流重连、`keep-open`/`keep-open-pause`、硬解后端到 GPU 上下文映射（Vulkan/NVDEC → `gpu-api=vulkan` + `gpu-context=winvk`，`d3d11va*` → `gpu-context=d3d11`，HDR 提示优先 d3d11）；补测试。
- 说明：`audio-files` vs `audio-add`、`vd-lavc-threads` 两处按约定需 Windows 实机核对后再决定是否提上游，本次未动。

## 四、Windows 实机验证清单（给 Windows 端 agent）

> 建议先确认 CI 的 Build + Test 已通过（push 到 `mpv-core` 会自动触发 `ci.yml`），再按下列清单逐项验证。

### A. 无痕浏览模式

1. 入口：「我的」页 →「我的收藏」标题行右侧新增两个图标：评论记录（列表图标）与无痕（眼镜图标）。
2. 点击无痕图标（需已登录）：弹出「仅本次 / 保存为永久」面板。
3. 选「仅本次」：无痕图标高亮变为三角帽带斜杠态，提示文案变为「无痕模式已开启（仅本次）· 点击退出」；搜索任意关键词 → 查看搜索历史不应新增该关键词；打开任意视频播放一段 → 观看历史/本机播放进度不应产生新记录（可在 B 站账号历史与再次打开该视频续播位置验证）；点赞/收藏/评论仍可正常操作。
4. 选「保存为永久」：退出程序重开 → 仍处于无痕模式；点击无痕图标退出 → 提示已退出，重开不再进入。
5. 未登录时点击无痕入口：应提示「登录后才能使用无痕模式」，不弹面板。
6. 关闭无痕后搜索/播放记录恢复正常写入。

### B. 本机评论记录

1. 在任意视频（或动态/专栏）发表一条评论；再回复一条楼中楼。
2. 「我的」→ 评论记录：能看到刚才两条，按时间倒序，显示来源标题/类型/时间与正文（表情可渲染）。
3. 点「打开来源」：视频评论应打开该视频并定位/高亮该评论；回复应定位到线程根；动态评论打开动态详情并定位评论区；专栏评论打开专栏页。
4. 点「删除记录」只删除本机记录，B 站上评论仍在；右下角「清空全部评论记录」只清本机。
5. 去视频评论区删除刚才发表的评论 → 回到评论记录页，该条应自动消失。
6. 设置 → 数据管理 → 关闭「记录评论」→ 再发表一条评论 → 不应新增记录；重新开启后恢复记录。
7. 重启程序后评论记录仍在（`%LocalAppData%\BiliDesk\comment_records.json`）。
8. 设置搜索：搜「评论记录」「无痕」「播放器主题」能找到对应项。

### C. 评论详情下划线 / 首页标签按压回弹

1. 打开视频 → 评论 tab：点进一条楼中楼的「评论详情」→ 顶部「评论」变「评论详情」，数量小标签不应再撑出多余宽度，底部横条应正好贴在「评论详情」文字下（不再多出一截）。
2. 点返回评论列表：文案回到「评论」，数量徽标恢复显示，底部横条宽度同步。
3. 首页五个分段标签（推荐/热门/直播/影视/番剧）与播放器「简介/评论」tab 点击时应有 1 → 0.9 → 1 的短暂按压回弹，文字不应整体位移/下划线错位。

### D. 播放器主题与顶栏太阳/月亮

1. 设置 → 通用 → 外观：原「控制栏配色」应已改名为「播放器主题」，位于「应用主题」附近；下拉三项应为「跟随应用主题 / 深色 / 浅色」。
2. 播放器顶栏「铺满窗口」右侧出现太阳/月亮按钮：浅色时显示太阳 `&#xE706;`，深色时显示月亮 `&#xE708;`，悬浮提示分别为「播放器主题: 浅色（点击切换到深色）」等。
3. 点一次按钮：播放器控制栏/弹层/提示气泡配色切换为另一态，设置页下拉同步；重启后保持（写入 `playerChromeTheme` 配置）。
4. 设置页把「播放器主题」设为「跟随应用主题」后，切换应用主题（深/浅）：播放器配色与顶栏图标都应跟着变。
5. 观察本分支尚未接入 PlayerChrome 的固定色区域（如部分背景/边带/字幕胶囊）：若发现某块颜色不跟随播放器主题且肉眼不适，记录具体位置给后续实机修订（本轮只移植了基础设施与本次上游改动）。

### E. 底部进度线与章节刻度

1. 播放一个有点播进度的视频，等控制栏自动收起（静止鼠标几秒）→ 视频区下沿出现细进度线（6px 半透明白轨 + 底部渐变压暗 + AccentBrush 已播段）。
2. 控制栏收起状态进度线应随播放平滑前进（每跳 500ms 补间），不逐帧跳动；鼠标移动唤出控制栏时进度线淡出。
3. 点击/双击/滚轮/右键手势仍正常（进度线 `IsHitTestVisible=False` 不拦截）。
4. 拖动进度条、键盘跳转、暂停、重播、换片：进度线位置应瞬切到真实位置，不出现"扫过去"的假动画；换片瞬间旧进度线不得残留。
5. 直播、听视频（聆听态）、播完页：不显示底部进度线，退出后恢复。
6. 有章节的视频（≥2 章）：进度条刻度为深色底衬 + 主题色芯的双色竖条，清晰可见；底部进度线上也有同款刻度；窗口缩放/全屏/铺满窗口后刻度位置重排正确，密集章节不会叠成一片。
7. 无章节视频：无刻度、无异常。

### F. 回归观察

- 关闭播放器多次、换片多次：无异常卡顿、内存不持续上涨、窗口可正常 GC（本轮新增了 `ThemeChanged` 订阅与退订）。
- 全屏/铺满窗口/小窗/HDR 不受本轮影响。
- 全量测试（Windows CI）：`dotnet build BiliDesk.sln -c Release` + `dotnet test BiliDesk.Tests/BiliDesk.Tests.csproj -c Release --no-build`。
- 若安装包由 CI 生成：安装后先打开一次确认无启动崩溃，再执行本清单。

## 五、构建与验证状态

- 本机（Linux）已执行：`/home/kash/dotnet-sdk/dotnet build BiliDesk.sln -c Release -p:EnableWindowsTargeting=true` → **0 warning / 0 error**（`BiliDesk` + `BiliDesk.Tests` 均生成成功）。
- **Windows CI（`ci.yml`，windows-latest）已通过**：run `50490690201` → Build ✅ + Test ✅，`Passed: 2179, Failed: 0, Skipped: 0`（修复 `07d5d62` 之后的全量结果）。
- **安装包已由 Windows CI 生成**：`package.yml` run `50490876827` 全绿（取最新稳定版 libmpv、构建、Inno Setup 编译安装器）。
  - 本地路径：`Publish/ci-20261220/BiliDesk-1.9.7-setup.exe`（51,463,271 字节）
  - SHA-256：`692557e1da333dd26ee13c932e53c4d13a0489a7c1140f709c7b896eb7193e7c`
  - provenance：`Publish/ci-20261220/libmpv-provenance.json`（mpv `v0.42.0-269-gafd386480`，ffmpeg `N-129782-ga08586ab6`，asset `mpv-dev-x86_64-v3-20261210-git-afd386480c.7z`）
  - 构建代码基点：`07d5d62`（报告补齐提交仅改本文件，不影响安装包内容）。
- 上游回馈分支已用同一命令构建通过（`BiliDesk.Tests` 0 error；仅上游既有 `UiFontTests` 不可达代码警告）。
- 静态复核（本机脚本）：`SettingsSearchCatalog` 与 `SettingsTabs.xaml` 标题一一对应（无缺失/无重复、旧「控制栏配色」已不存在）、`PlayerWindow.Reset` 字段清单两表无交集且新字段已登记、`PlayerThemeEntryTests` 判据均满足。

## 六、第二轮 Windows 实机验证（2026-12-20）与对应修正

实机依据 `temp/windows-real-test-report-20261220-round2.md`；被测安装包即 §五 的 `07d5d62` 包。

### 通过项

- A 无痕模式：入口/仅本次/保存为永久/重启持久/退出恢复/搜索历史不写入/播放进度不写入 均通过
- B 评论记录：发表与楼中楼回复记录、记录页展示、打开来源定位、只删本机、B 站删除后自动移除、重启持久 均通过
- C 评论详情徽标收起与恢复、D 播放器主题改名/选项/顶栏太阳月亮/持久化/跟随应用主题实时联动、E 底部进度线与章节刻度显示 均通过

### 修正项（本轮代码/文档）

1. **设置页「播放器主题」下拉与顶栏按钮不同步（问题 3）**
   - 根因：顶栏太阳/月亮调用 `ThemeService.SetPlayerChrome` 只改配置并广播 `PlayerChromeChanged`，设置页 `SettingsViewModel` 没订阅该事件，ComboBox 未重读 getter。
   - 修复：`SettingsViewModel` 构造订阅 `PlayerChromeChanged` / `ImageViewerThemeChanged`（图片查看器主题按钮同病一并修）与 `Incognito.Changed`；外部改动后刷新 `PlayerChromeSelected/Hint`、`ImageViewerThemeSelected/Hint`、`IncognitoEnabled/Hint`。
2. **设置搜索「无痕」无结果（问题 2）**
   - 修复：在设置 → 数据管理新增「隐私 → 无痕浏览模式」开关（与「我的 → 我的收藏」标题行无痕按钮读写同一个 `IncognitoService` 状态：勾选=开启并保存为永久，取消=退出），并在 `SettingsSearchCatalog` 登记索引；搜「无痕」「隐私」「隐身」可命中。
3. **关闭播放器后的 UI 冻结（问题 1，部分缓解 + 补诊断）**
   - 根因排查：关闭播放器后主窗口仍在屏幕上，但 `PlayerWindow.OnClosed` 仍以 `windowVisible: false` 调 `MemoryTrim.RequestIdleRelease`，会在 800ms 后于定时器线程排一次阻塞式 GC + LPT 压缩 + EmptyWorkingSet，是唯一与「关窗」强相关的重活。改为传 `windowVisible: true`（走后台并发回收，不再阻塞主界面）。
   - 补充冻结标记：`主窗口创建`、`主窗口首次显示`、`主窗口首次加载`、`首页首次挂载`、`窗口 Chrome 应用`、`卡片墙可见刷新`（此前 `卡片墙封面扫描` 只包住扫描，未包住前置 `UpdateLayout()`）。下次冻结时 `errors.txt` 的「UI 线程当前操作」会指出具体路径。
   - 仍待实机验证：启动后空跑 274.6s 等长冻结未定位；测试方式大量使用 UI Automation（单次遍历约 1.4s，WPF UIA provider 跨进程同步回调是已知高发卡顿来源）。下一轮建议：(a) 先不带 UIA 连接空跑 10 分钟对比冻结是否仍出现；(b) 若仍出现，取 `%LocalAppData%\BiliDesk\errors.txt` 冻结报告段的 `UI 线程当前操作` + 心跳 + 事件流水；(c) 按「启动 × N / 开关播放器 × 20 / 换片 × 20」压测记录冻结次数。
4. **B8 说明**：设置搜索「评论记录」「播放器主题」原先已命中；「无痕」经上述新增设置项后已可搜索命中（入口仍是「我的」页标题行按钮，设置页新开关与之同源）。
5. **未覆盖项**（A5 未登录无痕提示、B6 关闭记录评论后不落盘、C3 动画逐帧、E2–E5 手势/瞬换/直播/聆听/播完页隐藏、F 长时内存/GC、迷你小窗等）保留到下一轮验证清单。

### 第二轮修复后的验证产物

- 代码提交：`e98ac57`（CI run `50524911605`：Build + Test 全绿）
- 安装包：`Publish/ci-round2/BiliDesk-1.9.7-setup.exe`（51,457,222 字节）
  - SHA-256：`b2bbdf17fb12009e5df1a9cda66fbba43b3470f32cae83f4b3911106420a231d`
  - provenance：`Publish/ci-round2/libmpv-provenance.json`
  - 由 `package.yml` run `50525066834` 在 Windows runner 生成（最新稳定版 libmpv）
- 下一轮实机重点：问题 3（顶栏切换后设置页下拉即时同步）、问题 2（设置→数据管理→隐私→无痕浏览模式 + 搜索「无痕」命中）、问题 1（关闭播放器后冻结是否消失；启动后空跑及不带 UIA 对比；如仍冻结请取 `errors.txt` 冻结段含新标记的 `UI 线程当前操作` + 心跳 + 事件流水）


## 七、补做：上游 `549aaab` 右侧信息栏重排（参考 BiliSail）

本轮继续开发移植内容（尚未做 Windows 实机验证）：

- **固定「简介 / 评论」标签栏**移到滚动区之外（`InfoTabBar` + `ContentTabRow`），两个 tab 各自记忆滚动位置（`_infoTabScrollOffsets` / `_lastInfoTab` / `_tabScrollSwitchInProgress` / `_tabScrollGen`；换片时 `ResetInfoTabScrollState` 归零并滚回信息栏顶部）。
- **简介摘要重排**：UP 主 → 标题（右侧「展开简介 / 收起简介」带按压动画 `DescFoldButtonStyle`）→ 数据行（图标 + 文本，无分隔点）→ 单行六项操作栏 `ActionGrid`（图标在上、计数/短标签在下；`PlayersInfoLayoutPolicy` 在 130% 字号起整条切 3×2）；UP 主卡片底色/爱心图标去掉，对齐上游新样式。
- **简介/标签默认收起**：`DescFoldPolicy` 新语义（有简介或标签才给按钮；关掉相关视频强制展开不显示按钮）；`_descHasContent` 随详情/直播/本地文件/换片维护；标签到达后重算按钮。
- **合集 / 分P / 播放顺序**入口从 tab 行移到简介内容区的 `CollectionEntryBar`（胶囊样式 `InfoEntryChipStyle`），相关推荐去掉「相关视频」标题直接接列表（状态控件保留在隐藏容器），相关卡片放大到 128×72。
- **铺满窗口（详情栏展开）**内容列限宽 688 + 两侧 16 边距 = 720 居中，右下 FAB 与评论输入面板由 `UpdateInfoChromeAlignment` 对齐内容列右边。
- 本分支差异适配：保留图片查看器提示徽标 `Collapsed` 修复（657e188）；保留本分支原有 `OnInfoScrollChanged` 的 `RequestRestoreVisibleCommentCards`（DataBind 合并闸，避免 PTS FailFast）；保留 `Hairline*` 细线资源与 `AppBackgroundBrush` 背景。
- 相关文件：`Helpers/DescFoldPolicy.cs`、`Helpers/PlayerInfoLayoutPolicy.cs`、`Views/Windows/Player/PlayerWindow.{xaml,Detail,Ctor,CommentToolbar,Fullscreen,Danmaku,OnlineViewers,Reset,Actions,Loading,Live,LocalFile}.cs` 与对应测试 `DescFoldPolicyTests` / `PlayerInfoLayoutPolicyTests`。

验证状态：本机跨平台构建 `0 warning / 0 error`；纯逻辑单测随 Windows CI 验证；视觉/交互效果（固定标签栏、简介折叠、操作栏单行/3×2 切换、合集/分P/播放顺序入口、相关推荐、铺满模式居中、FAB 对齐）需在下一轮 Windows 实机按清单确认。


## 八、继续开发：软解帧级线程封顶（对齐上游 SoftwareDecodePolicy）

- 新增 `Playback/SoftwareDecodePolicy.cs`：按 CPU 逻辑核数取 `核数 / 4` 并夹在 2~4 条（16 核 → 4、8 核 → 2、4 核及以下 → 2），纯静态可单测。
- `Playback/Mpv/MpvOptions.cs`：`MpvGlobalOptions` 增加 `ProcessorCount`（默认 `Environment.ProcessorCount`，便于单测覆写）；当 `Hwdec == "no"`（显式软件解码）时写入 `vd-lavc-threads`，硬解路径不写（保持 mpv 默认）。
- 新增 `BiliDesk.Tests/SoftwareDecodePolicyTests.cs` 与 `MpvOptionsTests` 软解封顶断言。
- 说明：上游软件解码回退链路（`PlaybackCompatibility.ShouldDisableHardwareDecoding` / 画面冻结后自动切软解）本分支与上游实现不同，本轮仅先落地“软解线程封顶”这一条不依赖回退链路的确定性改进（仍需后续评估是否引入自动软解回退）。


## 九、继续开发：画面输出冻结自愈 + 自动软解回退（对齐上游 Vout/兼容性策略）

- 新增 `Playback/VoutFreezePolicy.cs`（适配 mpv `estimated-frame-number`）：音频继续而画面帧序号持续不涨（≥4s 且媒体时钟推进 ≥2.5s）判定画面冻结；每片最多自动恢复 2 次，之后 GiveUp 给用户提示；带沉降期、暂停/拖动/缓冲不计时、统计不可用保护。
- 新增 `Playback/SoftwareDecodeFallbackPolicy.cs` 与 `Services/PlaybackCompatibility.cs`（适配本分支 `HwdecMode` 设置）：首次画面冻结自动切软解保证当场恢复；稳定播放 ≥10 分钟后允许恢复硬解；恢复后再冻住才消耗重试额度，最多重试 2 次。
- 引擎侧：`MpvEngine.FrameNumber` 暴露帧序号；`MpvEngineHost.ForceSoftwareDecode` / `MpvEngine.ForceSoftwareDecode` 每次 load 走 `options/hwdec` 与 `options/vd-lavc-threads` 写全（硬件/软解切换不残留粘性配置），软解时自动套用 `SoftwareDecodePolicy` 2~4 线程封顶。
- `Views/Windows/Player/PlayerWindow.VoutRecovery.cs`：挂在 500ms 进度心跳上（采样降频 1s）调用冻结判定与稳定播放累计；恢复动作复用卡顿自愈的地址保鲜/重建链路（`RebuildMediaAndSeek` + `PlaybackCompatibility`）。
- 测试：新增 `VoutFreezePolicyTests`、`SoftwareDecodeFallbackPolicyTests`（来自上游，适配命名空间）。

验证：本机跨平台构建 `0 warning / 0 error`；行为与阈值逻辑待 Windows 实机验证。


## 十、继续开发：点播本地回放缓存（移植上游 issue #67 PlaybackCacheService）

- 新增 `Services/PlaybackCacheService.cs` / `PlaybackCacheEntry.cs` / `PlaybackCacheSession.cs`：仅监听 `127.0.0.1` 随机端口的极简 HTTP 代理，支持 GET/HEAD + 单 Range，读穿本地缓存文件；单流上限 1.5GiB、单窗口上限 4GiB（超预算淘汰闲置旧条目）；环境变量 `BILIDESK_PLAY_CACHE=0` 可整体关闭，失败一律回退直连；原 URL 为缓存键，重建/切清晰度复用同一缓存文件。
- 新增 `Helpers/ByteRangeSet.cs`、`Helpers/HttpRangeHeader.cs` 及对应测试；`Services/AppPaths.cs` 增加 `PlayCacheDir`（`%LocalAppData%\BiliDesk\pcache`）并纳入建目录/ResetCacheRoot；`App` 启动 `PruneStale`、退出 `Shutdown`。
- `PlayerWindow.Loading.BuildMedia` 把远端 http 流（点播视频/音轨）注册到本窗口 `PlaybackCacheSession` 并换成代理 URL，本地文件与直播直连；`PlayerWindow.OnClosed` 在原生引擎释放后销毁会话并删本窗口缓存文件；`_playCacheSessionTried` 登记 `PersistentFields`（每窗口只尝试建一次）。
- 与 upstream 的差异：upstream 的说明基于 libVLC，但代理对 mpv 的 HTTP 拉流同样适用；本分支集成落在平铺后的 `PlayerWindow.Loading/Lifetime/Reset`。
- 待实机验证：回退拖动是否明显减少 CDN 重拉、窗口关闭后 pcache 目录是否清空、异常退出后启动 PruneStale 是否清理残留、`BILIDESK_PLAY_CACHE=0` 回退直连。

验证：本机跨平台构建 `0 warning / 0 error`；功能与网络代理行为待 Windows 实机验证。
