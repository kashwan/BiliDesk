# AGENTS.md

## 项目一句话

B 站第三方 Windows 桌面客户端：WPF + .NET 10 + libmpv（VLC 已完全移除）。
本仓库是 [`kashwan/BiliDesk`](https://github.com/kashwan/BiliDesk) 的 `mpv-core` 分支，
**源码平铺在仓库根目录**，不使用上游 `main` 的嵌套结构。

## 构建与验证（先读这条）

**测试、运行与打包只能在 Windows 上做；编译可以跨平台。**

```powershell
dotnet build BiliDesk.sln -c Release
dotnet test BiliDesk.Tests/BiliDesk.Tests.csproj -c Release --no-build
```

- 在 Linux/macOS 上直接 `dotnet build` 会因 `net10.0-windows` + WPF 报 `NETSDK1100`
  （MSBuild 拒绝跨平台构建面向 Windows 的项目）。加一个属性就能**编译**：

  ```bash
  dotnet build BiliDesk.sln -c Release -p:EnableWindowsTargeting=true
  ```

  2026-12-12 实测（SDK 10.0.405，含单元测试工程）：3 个项目、0 error、0 warning。前提是
  `microsoft.windowsdesktop.app.ref` 在 NuGet 缓存里或能联网拉到。
- **`dotnet test` 在 Linux 上跑不了**：测试宿主要 `Microsoft.WindowsDesktop.App` 运行时，
  Linux 只有 `Microsoft.NETCore.App`。所以本地只能拿到"编译通过"，**测试结果必须来自 CI
  或 Windows 机器**。Inno Setup 打包同理只能在 Windows 上做。
- 没有 Windows 机器时，**CI 仍是第一道真实关口**：推到 `mpv-core` 会触发
  `.github/workflows/ci.yml`（Build + Test）。历史上的两次"本机没编译就提交"都是靠 CI 才发现的
  （`static class` 有状态、枚举改签名），所以**不要把 CI 当可选步骤**。
- 单元测试只覆盖纯逻辑类（解析器 / 策略 / 工具类），**不碰 WPF 与 libmpv**。
  任何涉及真实播放的改动（seek 落地、缓冲、硬解、自愈）CI 都验证不了，必须列进实机验证清单。
- 测试工程有若干**契约测试**会读仓库文件（`SettingsSearchTests`、`VersionConsistencyTests`），
  改动对应文件时它们会直接失败——这是有意的，别去放宽它们。

## 目录地图

| 路径 | 内容 |
| --- | --- |
| `*.cs` / `*.xaml`（仓库根） | 只剩 `App`。`MainWindow` 已收进 `Views/Windows/Main/` |
| `Playback/` | 播放内核抽象层：`MpvEngine`（语义翻译）、`MpvEngineHost`（HWND 绑定 / 生命周期）、`PlayerMedia`、**不依赖 Services 的播放策略**（`DecodeErrorPolicy` / `StallRecoveryPolicy` / `PlaybackEndPolicy` / `ResumePolicy`）。依赖 `SettingsStore` 的 `BufferPolicy` 仍留在 `Services/`，否则会形成反向依赖 |
| `Playback/Mpv/` | libmpv 薄封装：`MpvNative`（P/Invoke）、`MpvPlayer`（事件线程）、`MpvOptions`（选项矩阵）、`MpvLogDeduper` |
| `Services/` | 业务服务。`Services/Api/` = `ApiClient.*` 的 23 个分部（按接口域拆）；`Services/Diagnostics/` = `PlayerLog` / `DiagnosticsState` / `CrashDumpService` / `DiagnosticReportService` / `UiFreezePolicy` / `UiFreezeWatchdog`；`SettingsStore.*`、`PlayerService`、`BufferPolicy` 在根 |
| `ViewModels/` | MVVM 层，`SettingsViewModel.*` 按设置分组拆 |
| `Views/` | `Pages/`（主界面页）、`Windows/`（对话框等独立窗口 + 窗口基类 `FluentWindow`）、`Windows/Main/`（`MainWindow.*`，8 个分部）、`Windows/Player/`（`PlayerWindow.*`，46 个分部 + XAML；评论区 5 个、播放区 5 个，一个文件一件事）、`Controls/` |
| `Helpers/` | **不依赖可视树**的纯逻辑（单测落点）。`Helpers/Ui/` 是需要 WPF 的行为/动画/自绘面板，`Helpers/Interop/` 是 Win32 P/Invoke |
| `Models/` | 数据模型、枚举、静态目录（`QualityPreference`、`SettingsSearchCatalog`）。**一个主题一个文件**：不再有 `MiscModels` / `*AndMessageModels` 这种杂项桶 |
| `Themes/` `Assets/` | XAML 资源与图标 |
| `docs/` | 架构、开发、维护、libmpv 来源、第三方许可 |
| `installer.iss` `发布.ps1` | Inno Setup 脚本与发布脚本（**必须在仓库根**，工作流与文档都按这个路径引用） |

## 目录约定

- **命名空间不跟目录走**：整个 `Helpers/` 树（含 `Ui/`、`Interop/`）共用 `BiliDesk.Helpers`，
  `Services/Api/` 共用 `BiliDesk.Services`。子目录只用来给人导航。
  原因：XAML 里有 31 处 `xmlns:h="clr-namespace:BiliDesk.Helpers"` 映射，改命名空间要同步改
  XAML，并让上游 cherry-pick 大面积冲突。**这是有意选择，不要"修正"成 folder = namespace。**
- 新增纯逻辑 → `Helpers/`；新增 WPF 行为 / 自绘元素 → `Helpers/Ui/`；Win32 调用 → `Helpers/Interop/`。
- 新增一个 B 站接口域 → `Services/Api/ApiClient.Xxx.cs`（partial，不新建类）。
- 判据只有一条：**能不能脱离 WPF 单测**。能 → `Helpers/`；不能 → `Helpers/Ui/`。
- **一个文件一个主题**：不许在 `ApiClient.Xxx.cs` 里顺手定义通用扩展/工具类（历史上
  `StringExtensions` 就这么寄生在 `ApiClient.Download.cs` 末尾）。ApiClient 分部只放该接口域的取流/解析。

## 不要"顺手优化"掉的东西

这些看起来像可以整理的地方，但都是有原因的，动之前先读代码里的注释：

1. **`App` 留在根目录**：`App.xaml` 是 WPF 的 `ApplicationDefinition`，`App.xaml.cs` 是全局异常、
   `errors.txt` 轮转、单实例、诊断导出的落点，它不属于任何子系统。其余所有源码都已按职责归位
   （`MainWindow` → `Views/Windows/Main/`，播放器 → `Views/Windows/Player/`）。
2. **分部文件命名**：`PlayerWindow.Playback.cs`、`MainWindow.Navigation.cs` 这类命名就是导航入口，
   按功能找文件比按目录找快。
3. **`SettingsViewModel` 里重复的外观 / 弹幕 setter**：那是"只覆盖自己这一项"的有意写法，不要抽象。
4. **`PlayerEngineAdapter` 已更名 `MpvEngineHost`**：旧名字出现在注释里属于历史说明，
   不要再引入第三种叫法。
5. **`AppRecommendCursor` 与 `RecommendCursor`**：两套不同协议（App 端 `idx+pull`、网页端
   `fresh_idx/brush`），不能合并。
6. **`docs/maintenance.md` 里的 cherry-pick 检查项**：上游仍有 VLC 名词，合并时必须改。

## 改设置的固定动作

新增 / 删除 / 改名一个设置项，**四处都要动，少一处就静默失效**：

1. `Services/SettingsStore.Player.cs`（字段 + 属性 + 变更通知）与 `SettingsStore.Persistence.cs`（读写 + 夹取）
2. `ViewModels/SettingsViewModel.*.cs`（绑定属性 + 提示文案）
3. `Views/Pages/Settings/SettingsTabs.xaml`（行）
4. `Models/SettingsSearchCatalog.cs`（搜索索引）—— 漏了 `SettingsSearchTests` 会失败

## 版本号

程序版本在**四处**必须一致，`build-package.yml` 会校验：

- `App.xaml.cs` 的 `AppVersion`
- `BiliDesk.csproj` 的 `<Version>`
- `installer.iss` 的 `#define MyAppVersion`
- `发布.ps1` 的版本常量（`VersionConsistencyTests` 覆盖）

tag 形如 `v1.9.1-mpv-pre-YYYYMMDD-N` 时只校验前两段；tag 是 `v1.9.1` 这种纯版本号时才要求完全相等。

## 日志与诊断

| 位置 | 内容 |
| --- | --- |
| `%LocalAppData%\BiliDesk\errors.txt` | 应用错误。**所有写入必须走 `App.AppendWithRotation`**（>1MB 轮转，历史 >4MB 时只保留最后 1MB），否则会像 2026-12 那样涨到 16MB |
| `%TEMP%\player-debug.txt` | 播放器调试日志（`PlayerLog` 异步批量落盘） |
| 设置 → 关于 → 导出诊断 | 汇总引擎状态、设置快照、最近事件 |
| 冻结/延迟统计 | 只在有可见窗口时采样；系统睡眠/待机造成的迟到**不计入**（见 `Services/Diagnostics/UiLivenessGate`） |

调试开关（环境变量）：

- `BILIDESK_MPV_DEBUG=1` —— 接 libmpv 全量日志（默认只接 warn/error）
- `BILIDESK_DEV_BVID=<bvid>` / `BILIDESK_DEV_LIVE=<roomId>` / `BILIDESK_DEV_LOCAL=<path>` —— 直接打开播放器
- `BILIDESK_DEV_STALL_AT=<秒>` —— 到点强制走一次画面冻结自愈（仅 Debug）
- `BILIDESK_FORCE_SOFTWARE_RENDER=1` —— WPF 强制软件渲染
- `BILIDESK_SCROLL_PROBE=1` —— 滚动帧率探针（默认零开销）
- `BILIDESK_COMMENT_DEBUG=1` —— 评论内容窗口（恢复/预取/释放）每轮写一行到 `player-debug.txt`
- `BILIDESK_NO_COMMENT_RELEASE=1` —— 关闭评论卡离屏释放（A/B：崩溃/发虚是否来自这条链）
- `BILIDESK_COMMENT_RELEASE_SCROLLING=1` —— 视为"一直空闲"（≈旧行为：滚动中也按满额释放 + 允许回收；A/B 用）
- `BILIDESK_TEXT_DISPLAY=1` —— 评论正文改用 `TextFormattingMode=Display`（A/B：发虚是否来自字形定位）
- `BILIDESK_EMOJI_MODE=strip|joined` —— emoji 处理方式（A/B：崩溃是否来自 emoji 字体回退/切分）
- `BILIDESK_NO_EMOTE_IMAGES=1` —— B 站表情当纯文字，不插内联图片（A/B）
- `BILIDESK_COMMENT_DUMP=1` —— 每条评论的内容特征写进 `player-debug.txt`

## 提交与发布

- 分支：`mpv-core`；远端 `fork` = `kashwan/BiliDesk`，`origin` = `ABING1111/BiliDesk`（上游）。
- **分支模型（2026-12-12 定）**：
  · **`main` = 上游的镜像**，与 `origin/main`（`ABING1111/BiliDesk:main`）必须是**同一个提交**。
    不在 `main` 上提交、不在 `main` 上 merge、不用 GitHub 的「Sync fork」（它只会生成 merge 提交）。
    同步只有一条路（纯快进，不碰工作区）：
    `git fetch origin main && git update-ref refs/heads/main origin/main && git push fork main`。
  · **所有改动只针对 `mpv-core`**。它是本仓唯一的工作分支，构建 / CI / 发布都按它走；
    本仓与上游结构不同（源码平铺在根目录，不用上游的嵌套结构），这也决定了不能整支互相合。
  · 只有"确实要回馈上游"的改动才离开 `mpv-core`：在它上面挑出干净的提交另开一个主题分支，
    再向 `ABING1111/BiliDesk` 开 PR —— **不要把 `mpv-core` 整支合进上游**，反之也不要直接
    把上游 `main` 合进 `mpv-core`（要跟上游同步时按题材 cherry-pick，见 `docs/maintenance.md`）。
  ★ 教训（2026-12-12）：`main` 上曾摞着 11-25 的 7 个 `ci:` 提交，与上游分叉后「Sync fork」
    只能生成 merge 提交（`4da08b3`），`main` 从此快进不了。那几个提交已归档到
    `archive/main-20261212`（指到 `1aaad6fb`），确认不需要了可删。
- commit message 用中文，格式 `fix(player): …` / `feat(ui): …`，正文写清"为什么"与实机验证点。
- push 前检查是否被自动插入 `Co-authored-by` 等字段，有就删掉。
- 发布见 [`docs/development.md`](docs/development.md#发布)。
- **libmpv 永远用最新稳定版**：取包只有一处（`.github/scripts/fetch-libmpv.ps1`），
  `发布.ps1` 默认调它，CI 的 `build-package.yml` 也调它。不要在脚本里写死 DLL 哈希或版本号。
- 只在本地使用的 agent 目录（`.codegraph/`、`temp/` 等）写进 `.git/info/exclude`，
  **不要污染上游 `.gitignore`**。

## 文档索引

- [`docs/architecture.md`](docs/architecture.md) —— 模块地图与播放内核数据流（改播放相关代码前必读）
- [`docs/development.md`](docs/development.md) —— 本地开发、调试、打包与发布
- [`docs/maintenance.md`](docs/maintenance.md) —— 上游同步与 cherry-pick 检查项
- [`docs/libmpv-build.md`](docs/libmpv-build.md) —— libmpv 来源、版本与许可
- [`CHANGELOG.md`](CHANGELOG.md) —— 本分支变更记录
