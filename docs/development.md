# 开发与发布

## 1. 环境要求

| 项 | 要求 |
| --- | --- |
| 系统 | Windows 10 1809+ / Windows 11（WPF + Win32 CCD API，**没有跨平台方案**） |
| SDK | [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（x64） |
| 打包 | [Inno Setup 6](https://jrsoftware.org/isinfo.php)（仅发布时需要） |
| CPU | libmpv 用的是 shinchiro **x86-64-v3（AVX2）** 构建，需要 AVX2 指令集 |

## 2. 首次构建

```powershell
git clone --branch mpv-core https://github.com/kashwan/BiliDesk.git
cd BiliDesk

# libmpv 不进仓库（约 122MB）。用仓库里的脚本取最新稳定版：
pwsh -File .github/scripts/fetch-libmpv.ps1
#   → libmpv\win-x64\libmpv-2.dll + libmpv-provenance.json
#
# 文件缺失时工程仍能构建，只是播放内核不可用（MpvEngine.IsAvailable == false）

dotnet build BiliDesk.sln -c Release
dotnet test BiliDesk.Tests/BiliDesk.Tests.csproj -c Release --no-build
```

参考版本见 [`libmpv-build.md`](libmpv-build.md)。非 Windows 上可加
`-p:EnableWindowsTargeting=true` 仅做编译；`dotnet test` 与打包仍需 Windows。

## 3. 日常开发

```powershell
# 只编译主工程（比 sln 快一点）
dotnet build BiliDesk.csproj -c Debug

# 跑单个测试类 / 单个用例
dotnet test BiliDesk.Tests/BiliDesk.Tests.csproj --filter "FullyQualifiedName~MpvStallAndLogTests"
dotnet test BiliDesk.Tests/BiliDesk.Tests.csproj --filter "DisplayName~音轨时间戳"
```

> 测试只覆盖纯逻辑类。凡是"画面/声音/时序"相关的改动，单测通过**不等于**功能正确，
> 必须按下面 §5 的清单实机验证。

### 直接打开播放器（跳过首页）

| 环境变量 | 作用 |
| --- | --- |
| `BILIDESK_DEV_BVID=<bvid>` | 直接打开在线视频（走完整 DASH 取流路径） |
| `BILIDESK_DEV_LIVE=<roomId>` | 直接打开直播间 |
| `BILIDESK_DEV_LOCAL=<path>` | 直接播放本地文件（不联网） |
| `BILIDESK_DEV_STALL_AT=<秒>` | 到点强制触发一次视频流损坏自愈（仅 Debug 构建） |
| `BILIDESK_DEV_MULTI=1` | 允许启动多个实例 |

例：

```powershell
$env:BILIDESK_MPV_DEBUG="1"
$env:BILIDESK_DEV_BVID="BV1xx411c7mD"
dotnet run --project BiliDesk.csproj
```

## 4. 日志、诊断与调试开关

| 文件 | 位置 | 说明 |
| --- | --- | --- |
| 应用错误 | `%LocalAppData%\BiliDesk\errors.txt`（+ `.old`） | **必须**通过 `App.AppendWithRotation` 写；>1MB 轮转，历史 >4MB 时只留最后 1MB |
| 播放器调试 | `%LocalAppData%\BiliDesk\player-debug.txt` | `PlayerLog` 异步批量落盘（16KB / 1s） |
| libmpv 原生日志 | 同上（需 `BILIDESK_MPV_DEBUG=1`） | 默认只接 `warn`/`error`，重复消息按 5s 窗口折叠、每 20 条补一次汇总 |
| 诊断报告 | 设置 → 关于 → 导出 | 引擎状态、设置快照、最近事件、日志尾部 |

排查播放问题时按这个顺序看 `player-debug.txt`：

1. `[Timing] toPlay=… first-frame=…` —— 起播耗时
2. `[mpv] file-loaded` / `[mpv] hwdec 实际生效:` —— 解码器与硬解是否真的用上了
3. `[Seek] playback-restart 确认落地 target=… time=…` —— seek 是否落地、偏多少
4. `[AudioPts]` / `[VideoStall]` / `[Stall]` —— 三套自愈分别有没有触发
5. `curl` 相关 —— 网络层（HTTP/1.1 + 32MiB Range 是 2026-12 的针对性调整）

调试开关一览（`BILIDESK_DEV_*` 见 §3；A/B 开关用于排查"发虚 / 卡住 / 崩溃"，定位后可删）：

| 变量 | 作用 |
| --- | --- |
| `BILIDESK_MPV_DEBUG=1` | 接 libmpv 全量日志（默认只收 warn/error，重复消息按 5s 折叠、每 20 条补汇总） |
| `BILIDESK_FORCE_SOFTWARE_RENDER=1` | WPF 强制软件渲染 |
| `BILIDESK_SCROLL_PROBE=1` | 滚动帧率探针（默认零开销） |
| `BILIDESK_NO_UI_LATENCY=1` | 关掉 UI 延迟监控（诊断报告里少一项，零开销） |
| `BILIDESK_DISABLE_COVER_WINDOW=1` | 关掉封面内存管理（`CoverWindow`）：封面全部常驻，内存不回落但绝不会出现"封面不加载" |
| `BILIDESK_FORCE_TASKBAR_AUTOHIDE=1` | 强制走"最大化时让位自动隐藏任务栏"分支 —— 开发机任务栏默认不自动隐藏，用它核对几何 |
| `BILIDESK_COMMENT_DEBUG=1` | 每轮评论内容窗口（恢复/预取/释放）写一行 `[CommentWindow]`；开时另有 `[CommentRelease]` 逐卡记录 |
| `BILIDESK_NO_COMMENT_RELEASE=1` | 关闭评论卡离屏释放，判断崩溃/内存问题是否来自"释放-恢复"这条链 |
| `BILIDESK_COMMENT_RELEASE_SCROLLING=1` | 视为"一直空闲"（≈旧行为：滚动中也满额释放；默认滚动中小配额 + 停手 ≥600ms 满额排空） |
| `BILIDESK_TEXT_DISPLAY=1` | 评论正文用 `TextFormattingMode=Display`（字形按设备像素对齐），判断"发虚"是字形定位还是运动期重采样 |
| `BILIDESK_EMOJI_MODE=strip` / `joined` | emoji 处理方式：`strip` = 剥掉变体选择符/ZWJ/肤色修饰符后整段一个 Run；`joined` = 不切分整段一个 Run（默认按 cluster 切分 + emoji 段用 Segoe UI Symbol） |
| `BILIDESK_NO_EMOTE_IMAGES=1` | B 站表情 `[xx]` 当纯文字渲染，不插 `InlineUIContainer` 图片 |
| `BILIDESK_COMMENT_DUMP=1` | 每条评论把内容特征（长度/表情数/@数/vs16/ZWJ/代理对）写一行 `[CommentShape]` |
| `BILIDESK_NO_ENTRY_FADE=1` | 入场不做透明度动画；淡入会把子树放进离屏图层并随 8px 上浮被重采样，关后发虚消失则主因是透明度图层 |
| `BILIDESK_ENTRY_SNAP=0` | 关掉入场位移的「整设备像素量化」（默认开）；关后发虚回来则主因是运动中间帧落在小数设备像素 |

> `BILIDESK_DUMP_BOOTSTRAPPED` 不是开关：它是 `CrashDumpService` 重启被 dump 的进程时给自己打的外部哨兵，
> 别拿去当调试变量用。

## 5. 实机验证清单

CI 不加载 libmpv，下列项目只能在真机上看：

**每次播放内核改动都要过**

- [ ] 拖进度条 5 次（含一次 1 小时以上的大跨度），落点偏差 < 100ms，画面正常
- [ ] 续播：关掉播放器再打开，从上次位置接上
- [ ] 自然播完 → 停在最后一帧 + 「已播完」遮罩 → 点重播 / 拖进度条 / 自动连播
- [ ] 切换清晰度、切换分P、切换合集会
- [ ] 直播：进入、切清晰度、弹幕、退出（`duration` 必须仍是 0，进度条不可拖）
- [ ] 直播断流：**绝不出现「已播完 + 重播」**。人为断网 15s 再恢复，应看到
      `[Live] 断流重连第 1/3 次` → 自动续播；连续失败 3 次才出「直播连接中断，请点击重试」；
      主播真的下播时出「直播已结束」。日志里重连后 `host=` 应与上一次不同（换线路）。
- [ ] 直播弹幕长时存活：挂着看 1 小时以上，人为断网 2 分钟再恢复，弹幕应自动接上
      （不是"永久不动"）。累计断线 4 次以上仍能恢复 —— 预算在稳定 60s 后回满。
- [ ] 长视频弹幕覆盖：找一条 > 2 小时的视频，拖到最后 30 分钟，弹幕必须仍然存在
      （旧实现超过 6000 条后后半段一条都没有）。
- [ ] 听视频模式
- [ ] 全屏 / 小窗 / 铺满窗口
- [ ] 关窗后进程退出（不能残留 mpv 事件线程）
- [ ] **连开关 5 次播放器**（每次关掉再点一条新视频）：任务管理器里私有内存与句柄数不持续上涨，
      主界面焦点正常。这条验的是 `OnClosed` 真的执行了（2026-12 修：重入闸曾把最终 `Close()` 也挡掉，
      每看一个视频泄漏一个窗口）
- [ ] 暂停后切清晰度 / 大跨度拖动：新流起播后必须处于**播放态**，按钮图标与画面一致
      （mpv 的 `pause` 是全局属性，`loadfile` 不复位）
- [ ] 直播间快速 A → B → A：画面、弹幕、清晰度档位必须属于同一个房间
- [ ] 换片瞬间的旧日志不触发自愈（同一片反复切清晰度，不应出现无谓的"重建/原地重 seek"）
- [ ] 改一项设置后**立刻**关程序，重启确认该项保留（设置退出排空）
- [ ] 下载完成后立刻退出：下次打开离线缓存页，最后一条的封面/时长仍在

**自愈相关**

- [ ] 弱网下大跨度回跳，看是否出现 `[AudioPts] … 原地重 seek` 而不是 `[VideoStall] … 重建自愈`
- [ ] 人为断网 10s 恢复，看是否自愈
- [ ] `BILIDESK_DEV_STALL_AT=20` 强制触发冻结自愈

**界面（字号 / 行距 / 切页 / 播完页）**

- [ ] 设置 → 外观 → 字体大小逐档切换：卡片标题、列表、按钮文字都变，**图标不变形**
      （图标字体不参与缩放，放大后不该顶出容器）
- [ ] 行距逐档切换：那段「预览」示例当场变松/变紧；评论区、私信、简介正文同样变化
      （这三处是 `RichTextBox`，行距绑在 `FlowDocument` 上，XAML 令牌覆盖不到）
- [ ] 字号调到 130% 后：换行卡片标题仍是**整行**截断，不出现半行被切
      （限高走 `MhNxK` 令牌，写死像素就会切开）
- [ ] 播放器窗口开着时改字号：控制栏、弹层、倍速 HUD 都跟着变（HUD 是代码算的数值）
- [ ] 切页：导航项连点 5 次，无叠影、无空白帧、点击不被吞（Claude 式入场 170ms + 8px 上浮）
- [ ] 内嵌页（UP 主页/番剧/合集/我的空间）：进出时入场动画与导航页一致
- [ ] 播完页：窄窗（最小宽度）下推荐网格不裁切、互动按钮先收起而连播卡片保留；
      双击空白处切全屏，点按钮/滚动条不切；右键不切铺满

**评论 / 崩溃转储**

- [ ] 打开热门视频评论区，滚到底再切「热门/时间」，来回 5 次不闪退
      （#155/#157/#158 的 FailFast 只崩在"换行点落在 5px 边界"的评论上，必须**多刷几轮**）
- [ ] 评论/私信里带 emoji 的昵称（❤ ✨ ✅ ⭐ 这类不带变体选择符的）显示正常、不崩
- [ ] 楼中楼里 UP 主的回复：昵称后是**粉色方块 UP**，不是文字 `[UP]`；
      方块内的字垂直居中、不被正文行高撑高
- [ ] 评论区正文里的 @某人 点一下跳到对方主页；拖选那段文字**不**跳
- [ ] 设置 → 问题诊断 → 开启崩溃转储：提示"重启后生效"；重启后再进来看应显示"本进程已生效"
- [ ] 人为制造一次原生崩溃（或用 `Environment.FailFast` 的调试构建），
      `%LocalAppData%\BiliDesk\dumps` 下应出现 `BiliDesk-crash-<pid>-<时间戳>.dmp`，
      且进程退出码**不再**是 0x80131506
- [ ] 设置 → 播放：确认「跳过赞助片段」整块已消失，搜索"赞助"无结果

**硬解 / 渲染相关**

- [ ] 设置里切硬解后重开播放器，`[mpv] hwdec 实际生效:` 与请求一致
- [ ] 24fps 番剧在 60Hz 屏上看是否平滑（`SmoothMotion`）
- [ ] 长按倍速期间音画是否同步

## 6. 发布

### 版本号

四处必须一致（`build-package.yml` 与 `VersionConsistencyTests` 都会校验）：

- `App.xaml.cs` → `AppVersion`
- `BiliDesk.csproj` → `<Version>`
- `installer.iss` → `#define MyAppVersion`
- `发布.ps1` → `param([string]$Version = "…")`

### 本地打包（可选）

```powershell
# 默认会先取最新稳定版 libmpv（与 CI 同一个脚本），再打包
powershell -ExecutionPolicy Bypass -File 发布.ps1        # 产出 Publish\BiliDesk-安装器-files\
& "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" installer.iss
powershell -ExecutionPolicy Bypass -File 发布.ps1 -FixIntegrity
```

离线或想用自己编的 mpv 时加 `-SkipLibMpvFetch`（没有 provenance 会告警）。
**正式发版不要加** —— 约定就是"发版用最新稳定版"。

`Publish/` 是纯产物目录，每次发布整体清空；`installer.iss` 在仓库根，不在 `Publish/` 里。

### CI 发布（推荐）

| 工作流 | 触发 | 作用 |
| --- | --- | --- |
| `ci.yml` | push / PR 到 `mpv-core` | Build + Test，**第一道编译关口** |
| `build-package.yml` | 被调用 / 手动 | 调 `.github/scripts/fetch-libmpv.ps1` 取最新**稳定版** libmpv（拒绝 prerelease/draft、校验归档 sha256、核对 DLL 内嵌 commit）、构建、打包、上传安装器与 provenance |
| `release.yml` | 手动 | 调 `build-package.yml`，把安装包 + `libmpv-provenance.json` 挂到 Release |
| `package.yml` | 手动 | 只打包、不发 Release（排障用） |

发一个 pre-release：

```powershell
gh workflow run build-release --repo kashwan/BiliDesk `
  -f tag=v1.9.1-mpv-pre-20261207-1 `
  -f ref=mpv-core `
  -f prerelease=true `
  -f app_version=1.9.1 `
  -f sync_note="无上游同步" `
  -f notes="面向用户的变更要点（几条 bullet）"
```

### 发布说明（`notes`）怎么写

**Release 正文只写用户看得懂的变更要点**，几条 bullet 就够（新功能 / 行为变化 / 修了什么）。

不要写进 Release：实机验证清单、SHA-256、CI 运行号与测试条数、上游提交 sha 与移植取舍、
架构或代码位置。这些的落点是 `CHANGELOG.md`、commit message 与本文档 ——
Release 说明写长了等于没人看。

模板里固定不变的（版本号、内核与 AVX2 要求、.NET 运行时、provenance 指向）由
`release.yml` 自动带，`notes` 里不必重复；细节类信息收在正文的折叠块 `打包信息` 里。

发布后核对：

1. `gh run watch <id> --exit-status` 全绿（package + release 两个 job）
2. Release 里的 `BiliDesk-1.9.1-setup.exe` 与 `libmpv-provenance.json` 都在
3. `Release` 正文的变更要点与 `CHANGELOG.md` 对应版本的摘要一致
4. 核对 provenance 里的 mpv / FFmpeg 版本与安装包内 `THIRD-PARTY-NOTICES.txt` 一致

> 版本号是 `1.9.1`、tag 是 `v1.9.1-mpv-pre-…` 时，`build-package.yml` 会跳过 tag 一致性检查
> （tag 只是测试标签）。**不要在 tag 里写程序版本以外的语义**。
