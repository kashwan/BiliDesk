# 1.9.8 实机验证清单（给 Windows 端 agent）

本轮是**播放内核架构重构**（详见 `CHANGELOG.md` 1.9.8 段）。Linux 上只能编译，
`dotnet test` 与真实播放都必须在这台 Windows 机器上跑。**请把每一项的结果写进报告**，
不要只写"通过"——失败项要带日志片段与复现步骤。

## 已知的构建产物（第二轮：修复 F1–F5 后）

| 项 | 值 |
| --- | --- |
| 分支 / commit | `mpv-core` @ `49ac510f5ab79361e39a749534465eb36408f3fc` |
| 版本 | `1.9.8` |
| pre-release tag | `v1.9.8-mpv-pre-20261226-1` |
| 安装包 | `BiliDesk-1.9.8-setup.exe`（Release 附件） |
| CI（Build + Test） | `ci.yml` run `51906075668` — **success** |
| libmpv | 以 Release 附件 `libmpv-provenance.json` 为准（上一轮为 `mpv v0.42.0-269-gafd386480` / `FFmpeg N-129782-ga08586ab6`） |

> 本轮是**预发布 -1 实机报告（`temp/verify-1.9.8-windows-report.md`）的缺陷修复**，
> 不是新架构。完整改动见 `CHANGELOG.md` 1.9.8 段末尾「2026-12-26 实机报告（预发布 -1）后的修复」。
>
> CI 只跑了 Build + Test（不含 libmpv 的实机播放）。下面的清单是实机部分。
> 若你是在**本地源码**上验证：`git checkout 49ac510` 后按 §0 走一遍即可；
> 若直接装 `BiliDesk-1.9.8-setup.exe`：跳过 §0 的构建，但仍建议跑一遍
> `%LocalAppData%\BiliDesk\player-debug.txt` 的检查。

### 预发布 -1 报告（F1–F5）复测重点（第二轮必测）

> 除照常过 §1–§7，**以下 5 项必须逐项验证并给出日志行**。

| 项 | 操作 | 期望 |
| --- | --- | --- |
| F1 | 播放 1080P DASH 点播（如 BV1VvWX6YEjP）→ 切 720P（`VodSingle`）→ 等 ≥60s → 切回 1080P | 720P 正常有声音，日志**不出现** `[Audio] 自愈` / `[AudioOutage]`；切回后也正常 |
| F2 | 任意 DASH 点播 → 进入「听视频」→ 播放 ≥60s → 退出 | 聆听期有声音；日志**不出现** `[Audio] 自愈` / `[AudioOutage]`；退出后画面恢复 |
| F3 | 播放 HEVC 视频 BV1orCXzTEpL → 到约 02:12 → 关闭播放器 → 重新打开续播 | 即使 mpv 再报音频时间戳重置，`[mpv] 解码错误/音画失步 → 判定视频流损坏, 触发自愈` 每 30s 最多 1 条（同批不再 120 条）；UI 不出现持续数分钟冻结 |
| F4 | 启动后空放 ≥10s；打开播放器 30s 后关闭；记录 `errors.txt` 冻结 | 关闭播放器后冻结应不再出现（缓存删除已移后台）；**启动后长冻结是既有未定位项**，若仍出现请贴 `errors.txt` 的完整冻结现场（`UI 线程当时正在做` + `运行时读数` + 持续时长） |
| F5 | 拖动进度条 10 次（含大跨度） | 日志**不出现** `[Audio] 音量写回未生效(applied=0, want=...)`；音量保持正常；若 `async command failed` 再出现，请记录前后 5 行日志与时间点 |

> 判据提醒：`tracks=1` 在新日志里是**可用音轨 id 数**（1 条音频轨），不是轨道总数。
> 第二轮若 F1/F2 仍出现 `[Audio] 自愈`，请贴出对应时间段的 `[mpv] file-loaded`、
> `[Audio] 自愈`、`[AudioOutage]` 和 `[PlayEngine]` 周边行。

## 0. 先做：环境与构建

```powershell
# 1) 确认代码与版本
git branch --show-current          # 期望 mpv-core
git log --oneline -3
# 期望 App.xaml.cs 里 AppVersion = "1.9.8"

# 2) 取 libmpv（DLL 不入库，约 122MB）
pwsh -File .github/scripts/fetch-libmpv.ps1
#   → libmpv\win-x64\libmpv-2.dll + libmpv-provenance.json

# 3) 构建 + 全量测试
dotnet build BiliDesk.sln -c Release
dotnet test BiliDesk.Tests/BiliDesk.Tests.csproj -c Release --no-build
```

**把 `dotnet test` 的完整摘要（通过/失败条数、任何失败用例的完整报错）贴进报告。**

重点关注这几条新增/改动的测试：

- `AudioOutagePolicyTests`（8 条，含 `GaveUp` 断言）
- `AudioTrackSelectionTests`（4 条，新增）
- `MpvStallAndLogTests` 的 `升级重建后同一批解码报错不再反复触发`（新增回归）
- `PlayerEngineTests` 里的 `媒体源形态在信任边界校验`
- `PlayerWindowResetCoverageTests`（字段清单契约：新增的 4 个字段必须都登记了）
- `VersionConsistencyTests`（版本号四处一致）

## 1. 起播与基本播放

| # | 步骤 | 期望 |
| --- | --- | --- |
| 1.1 | 打开任意点播视频（DASH 双流） | 正常起播、有声音；**播放键图标是"暂停"（双竖条）**，不是"播放"三角 |
| 1.2 | 拖进度条 5 次（含一次 1 小时以上的大跨度） | 落点偏差 < 100ms，画面正常 |
| 1.3 | 关掉播放器再打开同一视频 | 从上次位置续播 |
| 1.4 | 自然播完 | 停在最后一帧 + 「已播完」遮罩；点重播 / 拖进度条 / 自动连播都正常 |
| 1.5 | 切换清晰度 | 新流起播后处于**播放态**（按钮图标与画面一致） |
| 1.6 | 切换分P / 切换合集 | 正常 |
| 1.7 | 暂停后切清晰度 / 大跨度拖动 | 新流起播后必须处于播放态（mpv 的 `pause` 是全局属性） |

> 1.1 是本轮**行为变化**：`IsPlaying` 现在由快照派生（要求 `!core-idle`），
> 而 `core-idle` 到 `playback-restart` 才翻转（旧实现 `file-loaded` 就置 Playing）。
> 若起播后按钮图标停在"播放"三角、但画面在动，就是这条回归。

## 2. 状态真源重构（本轮核心）

本轮把 UI 线程的 `mpv_get_property` 现读全改成读快照（纯内存）。验证重点是
**没有卡顿/错位，且 UI 显示的数值仍然正确**。

| # | 步骤 | 期望 |
| --- | --- | --- |
| 2.1 | 播放中拖窗口 / 全屏切换 / 铺满窗口 | 界面不卡顿（旧实现这些路径会调 `mpv_get_property`） |
| 2.2 | 观察时间文字、进度条、弹幕 | 三者一致推进，不跳、不回退 |
| 2.3 | 暂停/恢复 | 时间冻结/续跑正确；按钮图标正确 |
| 2.4 | 弱网（限速或断网）缓冲 | 缓冲遮罩正常出现/收起；缓冲结束后不残留遮罩 |
| 2.5 | 切清晰度、切分P、换合集 | 进度条/时间/时长都跟着新片重置（不残留上一条） |
| 2.6 | 直播 | `duration` 必须仍是 0，进度条不可拖（`LengthMs` 对直播恒 0） |
| 2.7 | 播放中打开设置改字号 | 控制栏、弹层、倍速 HUD 都跟着变 |
| 2.8 | 打开卡片悬停预览（若有） | 预览正常循环播放（`VideoPreviewService` 读 `TimePos` 现改读快照） |

**日志检查**：`%LocalAppData%\BiliDesk\player-debug.txt` 里不应出现新的异常/警告；
`[Engine]` 那行诊断信息应能正常打印（`MpvEngine.GetDiagnostics` 仍允许现读原生属性）。

## 3. 删除的画面冻结自愈（确认没有回归）

删掉 `VoutFreezePolicy` / `SoftwareDecodeFallbackPolicy` / `PlaybackCompatibility` /
`PlayerWindow.VoutRecovery.cs` 之后，确认原本由它兜底的场景仍有其它自愈接管。

| # | 步骤 | 期望 |
| --- | --- | --- |
| 3.1 | `BILIDESK_DEV_STALL_AT=20`（仅 Debug 构建） | 走的是**视频流损坏自愈**（`HandleVideoStalled` → 重建），不是画面冻结自愈；日志出现 `[VideoStall]` |
| 3.2 | 弱网下大跨度回跳 | 日志出现 `[AudioPts] … 原地重 seek` 而不是 `[VideoStall] … 重建自愈` |
| 3.3 | 人为断网 10s 再恢复 | 能自愈（位置冻结 → 重建 input） |
| 3.4 | 设置 → 播放 → 硬件解码改「软件解码」 | 生效；`[mpv] hwdec 实际生效:` 显示 `no` |
| 3.5 | 硬解改回「自动」 | 生效；不再有任何"自动切软解"的日志（那是已删除的链路） |

> 3.1/3.2 的判据：`estimated-frame-number` 恒等于 `time-pos × fps`，在 mpv 上"位置在走但帧号不涨"
> 永不成立 —— 所以那套自愈从来不会触发。删掉它之后，剩下三套自愈（卡顿 / 解码报错 / 音频掉线）
> 仍然各自独立工作。

## 4. 新增：音频掉线自愈

这套逻辑**正常情况下不会触发**（误伤防护：需要连续 3s 掉线 + 20s 健康才复位预算）。
验证重点是**不误伤**，以及**日志里没有无谓的 `[AudioOutage]`**。

| # | 步骤 | 期望 |
| --- | --- | --- |
| 4.1 | 正常播放 5 分钟（含拖动、暂停、切清晰度） | 日志里**不出现** `[AudioOutage]`（正常播放绝不该触发） |
| 4.2 | 纯视频（无音轨的本地文件或视频） | 不触发（`_sawAudio` 从未置真 → 天然免疫） |
| 4.3 | 直播 | 不触发（直播走直播重连，`AudioOutagePolicy` 里 `Suspend()`） |
| 4.4 | 暂停 / 拖动 / 切清晰度 / 长按倍速期间 | 不触发（`eligible=false` 时不计时） |
| 4.5 | 若实机真的出现"画面正常、就是没声音" | 日志应出现 `[Audio] 自愈: 检出音轨掉线(heartbeat, tracks=…) → SetAudioTrack(…)` 或 `[AudioOutage] … 重选音轨`，且声音恢复 |
| 4.6 | 听视频模式 | 正常；退出后视频能正常播回来 |

> 若 4.5 发生但没恢复：请把 `player-debug.txt` 里 `[Audio]` / `[AudioOutage]` 相关行完整贴出来。

## 5. 换片与状态清理

本轮新增了 `MpvPlayer.ResetPerFileSnapshot()`（`Load` 与 `START_FILE` 都调）。
★ 第二轮修复后它只清合成的 `FileLoaded/FileEnded/EndReason`：mpv 观察字段不清空
（mpv 属性通知是变化驱动的，清空后同值不会重推）；所以换片后如果观察到旧值瞬间仍在，
属于预期内，新片属性事件/`RefreshAudioTracks` 会立刻覆盖。

| # | 步骤 | 期望 |
| --- | --- | --- |
| 5.1 | 连续换 5 条不同视频（含直播 / 本地文件 / 点播） | 每条的时间/时长/音轨/缓冲状态都跟着重置，不残留上一条 |
| 5.2 | 直播 → 点播 → 直播快速切换 | `duration`、进度条可拖性、音量都正确 |
| 5.3 | 本地文件（离线缓存）播放 | 正常；有分轨音轨的能挂上 |
| 5.4 | 换片瞬间的旧日志 | 不触发无谓的自愈（同一片反复切清晰度，不应出现"重建/原地重 seek"） |
| 5.5 | 直播间快速 A → B → A | 画面、弹幕、清晰度档位属于同一个房间 |
| 5.6 | 1080P DASH ↔ 720P 单流 / 聆听模式反复切 ≥3 次 | 每次都有声；`aid` 始终为数字（日志无 `aid=-1` 误判） |

## 6. 既有清单（回归，必须过）

见 `docs/development.md` §5「实机验证清单」。本轮改动面较大，**至少过一遍"每次播放内核改动都要过"那一组**：

- [ ] 拖进度条 5 次（含一次 1 小时以上的大跨度）
- [ ] 续播
- [ ] 自然播完 → 重播 / 拖进度条 / 自动连播
- [ ] 切清晰度、切分P、切合集
- [ ] 直播：进入、切清晰度、弹幕、退出（`duration` 仍是 0）
- [ ] 直播断流：**绝不出现「已播完 + 重播」**
- [ ] 听视频模式
- [ ] 全屏 / 小窗 / 铺满窗口
- [ ] 关窗后进程退出（不能残留 mpv 事件线程）
- [ ] 连开关 5 次播放器：私有内存与句柄数不持续上涨
- [ ] 暂停后切清晰度 / 大跨度拖动：新流处于播放态
- [ ] 改一项设置后立刻关程序，重启确认保留
- [ ] 下载完成后立刻退出：离线缓存页最后一条封面/时长仍在

## 7. 报告格式

请按下面结构回一份 Markdown 报告：

```markdown
# 1.9.8 Windows 实机验证报告

## 环境
- Windows 版本：
- .NET SDK 版本：
- 显卡 / 驱动：
- libmpv provenance（mpv / FFmpeg 版本，见 libmpv-provenance.json）：
- commit：<git rev-parse HEAD>

## 构建与测试
- `dotnet build` 结果：
- `dotnet test` 摘要（通过/失败条数）：
- 失败用例（若有，贴完整报错）：

## 结果总表
| # | 项 | 结果 | 备注 |
| --- | --- | --- | --- |
| 1.1 | 起播与播放键图标 | PASS / FAIL | |
| ... | | | |

## 失败项详情
### <编号> <标题>
- 复现步骤：
- 实际现象：
- 期望：
- 日志片段（player-debug.txt 相关行）：
- 是否稳定复现：

## 日志与诊断
- `%LocalAppData%\BiliDesk\player-debug.txt` 里出现的 `[Audio]` / `[AudioOutage]` / `[VideoStall]` / `[Stall]` / `[AudioPts]` 行：
- `%LocalAppData%\BiliDesk\errors.txt` 是否有新内容：
- 设置 → 关于 → 导出诊断（若需要）：
```

**注意**：报告只写实测结果。没跑的项写"未跑"并说明原因，不要写"通过"。
