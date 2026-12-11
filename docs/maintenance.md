# 维护方式

## 仓库关系

- 上游基线：[`ABING1111/BiliDesk`](https://github.com/ABING1111/BiliDesk) 的 `main`；仅选择性 cherry-pick 与 mpv 分支无关的修复，不整支合并。
- 技术来源：[`ABING1111/BiliDesk#117`](https://github.com/ABING1111/BiliDesk/pull/117)（`YuiYuK1:feat/mpv-core`）。该 PR 仍是 Draft，本发行线在其基础上重构并继续独立维护。
- 本发行线是 [`kashwan/BiliDesk`](https://github.com/kashwan/BiliDesk) 的 `mpv-core` 分支（默认分支）；`main` 保留为历史/CI 过渡分支，不再用于源码发布。
- 上游旧版本 tag/Release 仅作历史记录；当前安装包只从本发行线产生。

## 分支与 tag 的清理规则

只保留**能追溯到产物的**引用，其余一律清掉 —— 引用越多，"哪个 tag 对应哪个安装包"就越难查。

**分支**：只保留 `mpv-core`（发行线）与 `main`（上游镜像）。功能分支合并后即删，
不要攒着当备份；真正的备份是 commit 本身，删分支不会丢。

**tag**：只保留有对应 GitHub Release 的 tag。删 tag 等于删掉"这版发过"这个事实，
所以顺序必须是"先确认没有 Release，再删 tag"。历史版本号本身由 Release 记录，
不需要用 tag 重复一遍。

清理前先算一遍，确认零信息损失：

```bash
# 每个 tag 的提交是否还能从 mpv-core 或上游 main 到达（到不了就是真删数据）
for t in $(git tag -l); do
  sha=$(git rev-list -n1 "$t")
  git merge-base --is-ancestor "$sha" HEAD || echo "只在 tag $t 里: $sha"
done
```

## Cherry-pick 上游提交后的检查

每次 cherry-pick 上游提交后都必须检查冲突与旧 VLC 名词/API：

- 把 `WriteLibVLCDebug` 改成 `PlayerLog.Write`。
- 删掉 `StartVideoBackdropFix` / `ApplyHwndHostLetterboxBackground` 等 VLC 专用调用。
- **SponsorBlock 相关 hunk 仍然一律丢弃，但这个功能 2026-12-11 已经按新数据源重做了**：
  上游那批补丁动的是旧实现（`Services/SponsorBlockService.cs` / `Models/SponsorModels.cs`
  里的旧类别表 / `PlayerWindow.Sponsor.cs` 里的旧查询与色块），这些名字在本分支已经不存在，
  冲突不要"补一段兼容代码"，直接删掉整块。

  现在的实现（要改它时按这几处看，别去翻旧提交）：
  · `Playback/SponsorSkipPolicy.cs` —— 挑哪些片段 / 这一拍该不该跳（纯逻辑，有单测）；
  · `Services/SponsorSegmentService.cs` —— 数据源（主站 + 镜像 failover、哈希端点、限流冷却、缓存）；
  · `Models/SponsorModels.cs` —— 片段模型 + 类别表（id / 中文名 / 色块颜色 / 归一化）；
  · `Views/Windows/Player/PlayerWindow.Sponsor.cs` —— 播放器侧的落地、跳过、提示、撤回、色块。

  ★ **数据源是活的，会换域名**。节点清单在 `BilibiliSponsorBlock/server_list` 的
  `data/servers.json`（每条的可用性由 CI 打 `/api/ready` 守着），客户端侧只认
  `SponsorSegmentService` 里的 `PrimaryServer` / `BackupServer` 两个常量。
  节点挂了就改那里，不要新增第三条请求路径。
  ★ **不能把旧的明文查询贴回来**：内置节点走 `GET /api/skipSegments/{sha256(bvid) 前 4 位}`
  （只发哈希前缀），`?videoID=` 明文查询只留给用户自建的老协议服务器。
  ★ 新增一个类别：`Models/SponsorModels.cs` 的 `All` 加一行 + `MarkColorHex` 给个颜色
  （设置页多选框和搜索索引都从 `All` 生成，不用另外改），并在单测里补一条。
- `PageTransition` / `UiTextScale` 是本分支**结构已分叉**的两块（策略层外提、令牌字典运行时生成），
  上游再动它们时优先看语义而不是逐行对 patch。
- 重新构建 + 跑测试后再发布。

## 发布

- 在仓库根目录运行 `发布.ps1` 生成安装器载荷，再用 Inno Setup 编译仓库根的 `installer.iss`。
- `Publish/` 是纯产物目录，每次发布由脚本整体清空；安装器源码 `installer.iss` 不在其中。
- CI 的 `build-package.yml` 会下载 shinchiro 最新的 `mpv-dev-x86_64-v3-*.7z`，校验归档与 DLL 哈希，把实际 DLL 的版本回填到安装包内的 `THIRD-PARTY-NOTICES.txt`，并生成 `libmpv-provenance.json`（asset、归档 SHA256、DLL SHA256、mpv/FFmpeg 版本）。
- `release.yml` 调用 `build-package.yml`，把安装包与 provenance 一起附加到 Release；`package.yml` 是手动打包入口。
- 版本号必须与 `App.xaml.cs`、`BiliDesk.csproj`、`installer.iss`、`发布.ps1` 一致；`VersionConsistencyTests` 会检查这一点。
