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
- **SponsorBlock 的旧实现已删除，上游那批 hunk 一律丢弃**：上游 2026-12 才移除这个功能，
  在那之前所有动到 `SponsorBlockService` / `SponsorSegment` / `SponsorMarks` / `SkipNotice` /
  设置项 `SponsorBlockEnabled` / `SponsorBlockCategories` 的补丁，本分支都已经没有对应代码。
  这类冲突不要"补一段兼容代码"，直接删掉整块 —— 原数据源（bsbsb.top）已停运，
  留着只会把每条视频的 BV 号继续发给第三方。

  ★ **但这是"删除实现"，不是"永久放弃功能"**。社区标注这类能力可能换一个数据源、
  或由别的分支给出新的客户端实现，将来完全可能重新加回来。真的要做时：
  1. 当作**新功能**实现 —— 新数据源/协议先查清（是否要账号、是否收费、隐私代价），
     不要为了"少改代码"去复活旧协议；
  2. 旧实现可以直接翻出来当参考，别 revert：删除提交是 `d19ea77`，
     删除前的播放器侧逻辑在同提交父版本的 `Views/Windows/Player/PlayerWindow.Sponsor.cs`
     （`git show d19ea77^:Views/Windows/Player/PlayerWindow.Sponsor.cs`），
     服务与模型是 `Services/SponsorBlockService.cs` / `Models/SponsorModels.cs`；
  3. 设置项照"四处一起改"的规矩来（`SettingsStore.*` / `SettingsViewModel.*` /
     `SettingsTabs.xaml` / `SettingsSearchCatalog.cs`），漏一处 `SettingsSearchTests` 会红。
- `PageTransition` / `UiTextScale` 是本分支**结构已分叉**的两块（策略层外提、令牌字典运行时生成），
  上游再动它们时优先看语义而不是逐行对 patch。
- 重新构建 + 跑测试后再发布。

## 发布

- 在仓库根目录运行 `发布.ps1` 生成安装器载荷，再用 Inno Setup 编译仓库根的 `installer.iss`。
- `Publish/` 是纯产物目录，每次发布由脚本整体清空；安装器源码 `installer.iss` 不在其中。
- CI 的 `build-package.yml` 会下载 shinchiro 最新的 `mpv-dev-x86_64-v3-*.7z`，校验归档与 DLL 哈希，把实际 DLL 的版本回填到安装包内的 `THIRD-PARTY-NOTICES.txt`，并生成 `libmpv-provenance.json`（asset、归档 SHA256、DLL SHA256、mpv/FFmpeg 版本）。
- `release.yml` 调用 `build-package.yml`，把安装包与 provenance 一起附加到 Release；`package.yml` 是手动打包入口。
- 版本号必须与 `App.xaml.cs`、`BiliDesk.csproj`、`installer.iss`、`发布.ps1` 一致；`VersionConsistencyTests` 会检查这一点。
