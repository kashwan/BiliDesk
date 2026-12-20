# 架构

改播放相关代码前先读完这篇。这里只写**看代码不容易一眼看出来**的结构与约束；
具体实现细节去读对应文件的注释（本仓库的注释密度很高，且记录了大量"为什么不能这样写"）。

## 1. 分层

```
App.xaml.cs ─────────────────── 启动、单实例、全局异常、errors.txt 轮转、诊断导出
   │
Views/Windows/Main/* / Views/Pages/* ─ 主界面导航（MainWindow 8 个分部）、页面
   │
ViewModels/* ─────────────────── MVVM（页面级 ViewModel + SettingsViewModel 分部）
   │
Services/* ───────────────────── 业务：Services/Api/（ApiClient.* 按接口域拆分）、
   │                            Services/Diagnostics/（PlayerLog / DiagnosticsState /
   │                            崩溃转储 / 诊断报告 / UI 冻结看门狗）、
   │                            SettingsStore.*、PlayerService、BufferPolicy、缓存
   │
Views/Windows/Player/PlayerWindow.* ─ 播放器窗口（46 个分部：Playback / Recovery / Loading /
   │                            Danmaku / Subtitle / Chapters / MiniWindow / …；评论区按职责分成
   │                            Comments / CommentToolbar / CommentContentWindow / CommentThrottle /
   │                            CommentDetail，播放区分成 Playback / PlaybackStall / PlaybackRate /
   │                            PlaybackSelfHeal / PlaybackMemory，一个文件一件事）
   │
Playback/MpvEngineHost ───────── 宿主边界：延迟创建、HWND 绑定、事件转发、幂等 Dispose
   │
Playback/MpvEngine ───────────── 语义翻译：把"播放器语义"映射到 libmpv，把 mpv 事件映射回上层事件
   │
Playback/Mpv/MpvPlayer ───────── libmpv 薄封装：选项写入、命令、属性观察、事件线程
   │                            （同时维护 MpvPlaybackSnapshot = 观察属性缓存，唯一状态真源）
   │
Playback/Mpv/MpvNative ───────── P/Invoke
```

两条硬边界：

- **`PlayerMedia` 是唯一允许跨越"播放器语义"的类型**。VLC 时代的 `input-slave` /
  `:demux=avformat` / `:start-time` 这类实现细节不允许出现在它里面。
  它带显式的 `Kind`（VodSingle / VodDash / Live / LocalFile），进引擎前在
  `Validate()` 校验形态（DASH 必须带音轨、直播不接受独立音轨）。
- **`PlayerWindow` 不直接调 `MpvPlayer`**，只通过 `MpvEngineHost`。这样引擎可以被替换/被测试替身替换。

### 状态真源（重要）

**`MpvPlaybackSnapshot` 是唯一状态真源**，由 `MpvPlayer` 在事件线程上根据 mpv 的
属性观察（`mpv_observe_property`）维护，读是纯内存操作。`MpvEngine` 不维护第二份
状态机：`State` / `IsPlaying` / `TimeMs` / `LengthMs` / `Rate` / `Volume` 全部从快照派生。

为什么必须这样：`mpv_get_property` 要拿 mpv 核心锁，加载/seek/缓冲期间会阻塞调用线程，
而读时间/时长的是 UI 线程的 500ms 进度心跳。**UI 线程禁止现读原生属性**，只有诊断
（`MpvEngine.GetDiagnostics`）这类低频路径才允许。

### 目录约定（为什么命名空间不跟目录走）

`Helpers/` 按"能不能脱离 WPF 单测"分三档：根目录 = 纯逻辑，`Helpers/Ui/` = 需要 WPF 的
行为/动画/自绘面板，`Helpers/Interop/` = Win32 P/Invoke。`Services/Api/` 收拢 `ApiClient.*` 的
23 个分部。

**字号 / 行距令牌**（`Helpers/Ui/UiTextScale.cs`）：XAML 里文字字号写 `{DynamicResource FsN}`、
行距写 `{DynamicResource LhN}`、多行限高写 `{DynamicResource MhNxK}`，运行时由这个类往
`Application.Resources` 里那本**运行时建的**令牌字典写值。改设置 = 改字典里的 Double，
所有引用自动重新解析 —— 不遍历可视树，未创建的窗口也天然是新字号。
图标字体不参与缩放（字形按方块尺寸设计）。`RichTextBox` 没有 `LineHeight` 依赖属性，
评论/私信/简介的行距绑在 `FlowDocument` 上（`BindRichTextLineHeight`）。

**但三个目录共用同一个命名空间**（`BiliDesk.Helpers` / `BiliDesk.Services`）：
XAML 里有 31 处 `xmlns:h="clr-namespace:BiliDesk.Helpers"`，改命名空间要同步改 XAML，
并让上游 cherry-pick 大面积冲突。子目录只服务于"人找文件"，不参与类型解析。

## 2. 一次播放的完整路径

```
ApiClient.GetPlayUrlAsync(bvid, cid, qn)
  ├─ 选流：DASH 优先（dash.video / dash.audio），≤720P 且 durl 真的给到请求档位时才走 durl 单流
  └─ 产出 (url, audioUrl, qualities, actualQn, remux?)
        │
PlayerWindow.BuildMedia ── BufferPolicy.Resolve(kind, url, shortVideo, userMs, auto) → PlaybackBufferPlan
        │                   PlaybackBufferPlan(ForwardCacheSeconds, DemuxerMaxBytesMb, DemuxerMaxBackBytesMb)
        ▼
MpvEngine.Play(PlayerMedia) → MpvMediaRequest（补 SmoothMotion / 缓存三项）
        ▼
MpvPlayer.Load(request)
  ├─ 全局选项：裸选项名（选项名即属性名，无前缀；http-header-fields、hr-seek、audio-pitch-correction、缓存三项、网络层）
  └─ loadfile <url> replace（mpv_command_async，不阻塞 UI）  ← 不带起播位置，续播在起播后做（见下）
        ▼
FILE_LOADED ──→ Playing；若是 DASH，紧接 audio-add <audioUrl>（带 load serial 防串片）
        ▼
playback-restart ──→ 首帧计时收尾、hwdec 实际生效上报、缓冲遮罩收
        ▼
若目标 > 0：PlayerWindow 调 `_engine.SeekTo(resumeTarget)` → `seek absolute+exact` + 看门狗
```

**续播位置不经过 `loadfile`**：续播目标必须先用**真实流长**夹取/校验（`ResumePolicy`），
而那是文件加载之后才知道的——`loadfile` 的 `start=` 只能无条件跳，落在片尾就会制造假 EOF。
所以 `PlayerMedia` 里没有起播位置字段，统一在起播确认后精确 seek（`_resumeAfterSwitchMs`）。
另外 `file-local-options/<name>` 在没有文件加载时写入会报错并**静默回落成全局**，也不要走那条路。

## 3. 事件语义（谁代表"真的开始了"）

| mpv 事件 / 属性 | 本项目事件 | 说明 |
| --- | --- | --- |
| `file-loaded` | `Playing` | **只是文件读完**，画面还没出来。不要在这里收首帧遮罩 |
| `playback-restart` | `PlaybackRestarted` | 真正开始出帧 / seek 后恢复。首帧计时、hwdec 上报、缓冲遮罩都以它为准 |
| `MPV_EVENT_SEEK` | `Seeked` | 命令被受理，**不代表画面到位**。用来区分"这次 playback-restart 是 seek 引起的" |
| `paused-for-cache` + `cache-buffering-state` | `BufferingChanged` | mpv 原生缓冲状态，不再靠猜 |
| `eof-reached` / `end-file(eof)` | `EndReached` | `keep-open=yes` 停在最后一帧；`_endRaised` 防双触发；`eof-reached` 只在当前文件 FILE_LOADED 后才接受 |
| `end-file(error)` | `EncounteredError` | |
| warn 日志 | `VideoStalled` / `AudioPtsResetDamaged` | 见 §5 |

事件在 mpv 的事件线程上触发，`PlayerWindow` 侧一律 `Dispatcher.BeginInvoke` 并带 `_mediaEpoch` 丢弃旧 input 的迟到事件。

## 4. seek 的三层结构

1. **命令层**：`MpvOptions.BuildSeekCommand(seconds)` → `["seek", "<sec>", "absolute+exact"]`。
   flags **必须合成单个 token**；拆成两个参数会返回 `MPV_ERROR_INVALID_PARAMETER`，命令不执行，
   而调用方若不看返回值就是**完全静默**的 no-op（这是 mpv 迁移后最严重的一次事故）。
2. **看门狗层**：`PlayerWindow.MarkSeekIssued(target)` 记下目标、起点、期限；
   `ClearSeekWatchdog` 收尾。确认信号有两个：`Seeked` 之后的 `PlaybackRestarted`（位置贴近目标），
   或轮询发现位置已经落到目标附近。
3. **兜底层**：看门狗放弃后 `RebuildMediaAndSeek(target)` 重建 input。**只在放弃时**用，
   不要让它成为常规路径（重建要新建 TLS + 重新 audio-add，有明显停顿）。

判定"是否落地"的纯逻辑在 `Helpers/SeekLandingPolicy.cs`，可单测。

## 5. 自愈矩阵（四套，互相独立，别合并）

| 触发 | 判定 | 动作 | 代码 |
| --- | --- | --- | --- |
| 位置长时间不推进 | `StallRecoveryPolicy`（缓存还在涨就不算冻住；有重建预算与退避） | 提示 → 重建 → 放弃 | `Playback/StallRecoveryPolicy.cs` |
| 解码连续报错 / mpv 报音画失步 | `DecodeErrorPolicy`：10s 内 3 条，或 `Audio/Video desynchronisation detected` 立即 | 重建 input | `Playback/DecodeErrorPolicy.cs` |
| 外挂音轨时间戳重置后紧跟解码报错 | 同上策略的 `AudioPtsResetDamaged`：1.5s 宽限窗内的解码报错；30s 内最多重 seek 2 次 | **原地重 seek**，压不住才升级重建 | 同上 + `PlayerWindow.HandleAudioPtsResetDamaged` |
| 有音频链 → 之后没了 | `AudioOutagePolicy`（纯快照：可用音轨数 / `aid` / `current-ao`） | 重选音轨 → 重建 → 放弃 | `Playback/AudioOutagePolicy.cs` + `PlayerWindow.AudioRecovery.cs` |

**已删除：画面冻结自愈（VoutFreezePolicy）与自动软解回退。**
判据原本是 `estimated-frame-number` 是否增长，但该属性在 mpv 源码里就是
`round(get_current_pos_ratio() * get_frame_count())`，而 ratio 来自 `playback_pts`（即 time-pos）
—— 它恒等于 `time-pos × fps`，"位置在走但帧号不涨"永远不可能成立。mpv 也没有
"已渲染帧计数"这种属性（`frame-drop-count` 只在 `framedrop=vo` 时计数，默认关闭）。
硬解失败现在由用户的设置（`HwdecMode`）决定，不再自动切换。

不属于自愈、但同样挂在 500ms 心跳上的还有**空降助手**（社区标注片段跳过）：
判定在纯逻辑 `Playback/SponsorSkipPolicy.cs`（cid 必须一致、只认 `skip`、负票数不跳、
距片段尾巴 <1.2s 不跳、处理过的片段不重跳），数据源在 `Services/SponsorSegmentService.cs`。
跳过动作**复用用户拖进度条那条路**（`MarkSeekIssued` + 设 `Time`），不另写 seek；
查询与取流并行、**不挡起播**，任何失败都降级成"这个视频没有片段"。
设置页的「测试连接」另走 `GET /api/status/uptime`，只探测节点可达性，
不发 BV 号、不写缓存、与跳过开关无关。

第三条是 2026-12 修的：mpv 在 |Δpts| ≥ 5s 时 `reset_playback_state()`，它把**视频解码器一起重置**
却不重新定位解复用器，于是 HEVC 从 GOP 中间开始解码、连报缺参考帧。重建治标不治本
（下次大跨度回跳还会再来），而 mpv 的 seek 会同时 seek 主 demuxer 和外挂音轨，正好冲掉陈旧包。

**直播的 EOF 不是自愈，是断流**：`PlaybackEndPolicy` 对 `isLive` 永远不返回 `Finished`，
只返回 `ReconnectLive`（预算 3 次）或 `Fail`。重连走 `PlayerWindow.LiveReconnect.cs`：
重取 playurl → 优先换一条 host 不同的线路 → Stop 旧 input → 重新起播，**不动弹幕 WS**。
mpv 上断流常常以 `end-file error` 而不是 `eof-reached` 收场，所以 `EncounteredError` 那条路
在"已经真的播起来过"时也分流到同一条重连链。

## 6. 缓冲

`BufferPolicy.Resolve` 产出 `PlaybackBufferPlan`，按片源类型分档：

| 类型 | 前向 | 回退 |
| --- | --- | --- |
| VOD (DASH) | 64 MiB | 64 MiB |
| 直播 | 32 MiB | 0 |
| 听视频 | 16 MiB | 16 MiB |
| 短片（≤1min） | 16 MiB | 16 MiB |

前向**秒数**（`cache-secs`）分三档：点播 1s、听视频 2s、直播 3s（手动档直播保底 2s，
夹取 1000~10000ms）。点播/听视频叠加"同线路反复卡顿 +1s"，直播叠加"同线路 5 分钟内
断流 2 次 +1s"——两者分开记账，因为直播不进卡顿检测（见 `BufferPolicy.ResolveLiveCaching`）。

**只设 `demuxer-readahead-secs` 是无效的**：`cache=yes` 时默认极高的 `cache-secs` 会覆盖它，
实际由固定 32 MiB 决定。所以 `BuildStreamOptions` 同时写 `cache-secs` / `demuxer-max-bytes` /
`demuxer-max-back-bytes`。用户设置的"固定预读毫秒数"经 `ForwardCacheSeconds` 进入 `cache-secs`。

## 7. 已知坑（都是踩过的，别再踩）

| 坑 | 事实 |
| --- | --- |
| `seek` 参数 | flags 必须单个 token（`absolute+exact`） |
| `loadfile` 第 4 参（per-file options） | 带查询串/逗号的 URL 会让选项解析器报 `Expected '=' and a value`，整条 loadfile 失败；本项目**不用它**（外部音轨走 `audio-add`，续播走起播后 seek） |
| `audio-files=` | 遇到带查询串/逗号的 URL 会解析失败（`Expected '=' and a value`），DASH 音轨必须 FILE_LOADED 后 `audio-add` |
| `estimated-frame-number` | 由 `time-pos × fps` 推算（不是真实出帧计数），**判不了画面冻结**；本项目已删掉用它做判据的自愈 |
| `avsync` | vout 停止出帧后 `update_av_diff` 不再被调用，会停在旧值或归 0，**判不了完全冻住** |
| `hwdec=d3d12` | 不是 mpv 官方 hwdec（issue #12071 未决）；只有非官方 `d3d12va-copy` |
| Vulkan | 只设 `gpu-api=vulkan` 不够，Windows 上还要 `gpu-context=winvk` |
| `hwdec-current` | `FILE_LOADED` 时还是空串，解码器尚未初始化；要在第一次 `playback-restart` 读 |
| `SurfaceHandle == 0` | 此时创建 mpv 会弹出独立窗口；必须挂起 media 等 `SurfaceReady` |
| HTTP/2 | 实机日志里 framing 错误伴随卡顿与 A/V 失步，网络层强制 `curl-http-version=1.1`；点播加 `curl-max-request-size=32MiB` 拆长连接 |
| WPF + HDR | `D3DImage` 走 SDR/D3D9Ex，无法把 HDR swapchain 交给 DWM。HDR 需要 WinUI3/DirectComposition，**不要为 HDR 重写渲染架构** |

## 8. 硬解与渲染的现状

- 选项矩阵在 `MpvOptions.BuildGlobal` / `BuildStreamOptions`，硬解枚举在 `Models/HwdecMode.cs`。
- `HwdecMode` 的 UI 用显式 `(Label, Mode)` 映射，**不要退回"下标=枚举值"**（删枚举项会错位）。
- 24fps 平滑播放（`SmoothMotion`，默认开）：VOD 用 `video-sync=display-resample` + 插帧，
  直播退回 `video-sync=audio`。改动后需重开播放器窗口生效。
- 每帧参数（`video-sync` / `interpolation`）在每次 `Load` 重写，避免上一条残留。

## 9. 想加一个播放相关的设置？

1. `Services/SettingsStore.Player.cs` + `SettingsStore.Persistence.cs`
2. `MpvEngine` 构造时从 `PlayerEngineOptions` 读（一次性配置）**或** `MpvOptions.BuildStreamOptions` 每条 input 写
3. `ViewModels/SettingsViewModel.Playback.cs` + `SettingsTabs.xaml` + `SettingsSearchCatalog`
4. 纯逻辑抽到 `Helpers/` 或 `Playback/`，在 `BiliDesk.Tests/` 钉住
5. 在 `MpvEngine.GetDiagnostics()` 里加一行，便于实机排查

> 区分"一次性"与"每条 input"很重要：mpv 的 `video-sync` / `interpolation` 这类在 Load 时重写，
> 而 `hwdec` / `gpu-api` 只能建实例时设。放错位置会表现为"改了设置没反应，重开播放器才生效"。
