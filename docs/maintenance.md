# 维护方式

## 仓库关系

- 上游基线：[`ABING1111/BiliDesk`](https://github.com/ABING1111/BiliDesk) 的 `main`；仅选择性 cherry-pick 与 mpv 分支无关的修复，不整支合并。
- 技术来源：[`ABING1111/BiliDesk#117`](https://github.com/ABING1111/BiliDesk/pull/117)（`YuiYuK1:feat/mpv-core`）。该 PR 仍是 Draft，本发行线在其基础上重构并继续独立维护。
- 本发行线是 [`kashwan/BiliDesk`](https://github.com/kashwan/BiliDesk) 的 `restructure-mpv-core` 分支；`main` 保留为历史/CI 过渡分支，不再用于源码发布。
- 上游旧版本 tag/Release 仅作历史记录；当前安装包只从本发行线产生。

## Cherry-pick 上游提交后的检查

每次 cherry-pick 上游提交后都必须检查冲突与旧 VLC 名词/API：

- 把 `WriteLibVLCDebug` 改成 `PlayerLog.Write`。
- 删掉 `StartVideoBackdropFix` / `ApplyHwndHostLetterboxBackground` 等 VLC 专用调用。
- 重新构建 + 跑测试后再发布。

## 发布

- 在仓库根目录运行 `发布.ps1` 生成安装器载荷，再用 Inno Setup 编译仓库根的 `installer.iss`。
- `Publish/` 是纯产物目录，每次发布由脚本整体清空；安装器源码 `installer.iss` 不在其中。
- CI 的 `build-package.yml` 会下载 shinchiro 最新的 `mpv-dev-x86_64-v3-*.7z`，校验归档与 DLL 哈希，把实际 DLL 的版本回填到安装包内的 `THIRD-PARTY-NOTICES.txt`，并生成 `libmpv-provenance.json`（asset、归档 SHA256、DLL SHA256、mpv/FFmpeg 版本）。
- `release.yml` 调用 `build-package.yml`，把安装包与 provenance 一起附加到 Release；`package.yml` 是手动打包入口。
- 版本号必须与 `App.xaml.cs`、`BiliDesk.csproj`、`installer.iss`、`发布.ps1` 一致；`VersionConsistencyTests` 会检查这一点。
