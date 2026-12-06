# libmpv 构建来源与许可

播放内核用 [shinchiro](https://github.com/shinchiro/mpv-winbuild-cmake) 的 Windows 构建
（x86-64-v3 / AVX2）。

## 规则：发布永远用最新稳定版

**取包逻辑只有一处**：[`.github/scripts/fetch-libmpv.ps1`](../.github/scripts/fetch-libmpv.ps1)。
CI（`build-package.yml`）与本地发布（`发布.ps1`，默认就走）都调它，所以两边的包必然同源。

它做四件事：

1. 读 GitHub 的 `/releases/latest` —— 该端点只返回**非 prerelease、非 draft** 的 release；
   脚本再显式断言一次这两个标志为假，避免 API 语义变化后静默取到测试构建。
2. 只认 `mpv-dev-x86_64-v3-YYYYMMDD-git-<commit>.7z`（同一 release 里还有 i686 / aarch64 / 非 v3），
   并按包名里的日期倒序取最新。
3. 用 release asset 自带的 `digest`（sha256）校验下载到的归档。
4. 解出 `libmpv-2.dll` 后，**核对 DLL 内嵌的 mpv commit 与包名一致** —— 这是"取错文件 /
   归档被替换"的唯一硬证据。然后把结果写进 `libmpv/win-x64/libmpv-provenance.json`。

发布脚本**不再持有写死的哈希**，它只读这份 provenance 校验 DLL 并生成 Release 附件
（历史教训：哈希写死在脚本里，CI 换成新构建后必然对不上）。

### 当前取到的版本（截至 2026-12-06）

| 项 | 值 |
| --- | --- |
| release | `20261204`（published 2026-12-04） |
| 资产 | `mpv-dev-x86_64-v3-20261204-git-97f1d50712.7z` |
| 归档 SHA-256 | `f38a78dfbdc44deb08ca04fc213799e98ff2f81188d41eea3f9dda0bd0eadcec` |
| 归档大小 | 33,546,355 字节 |
| mpv | `v0.42.0-248-g97f1d5071` |
| FFmpeg | `N-129488-g2c28a8c9a` |
| 架构 | x86-64-v3（AVX2 / BMI2 / FMA，需 CPU 支持） |

> 这张表只是**写文档时的快照**，不参与任何校验。每次发版实际用的是哪一版，
> 看该 Release 附带的 `libmpv-provenance.json` —— 它由取包脚本在构建机上实测生成。
> 上一次记录的本地参考构建是 `mpv-dev-x86_64-v3-20261111-git-bcde6b93cc`
> （`v0.42.0-38-gbcde6b93c` / `N-128766-gcd4e96eb3`），现已过期。

## 手工放置（离线 / 自制构建）

```powershell
# 从 SourceForge 下 mpv-dev-x86_64-v3-*.7z, 解出 libmpv-2.dll 后:
libmpv\win-x64\libmpv-2.dll
```

没有 `libmpv-provenance.json` 时，`发布.ps1` 只告警、跳过哈希校验，Release 附件里的来源信息
也会不完整 —— 这是给开发路径留的口子，正式发版不要这么干。

## 许可

- mpv 本体为 **GPLv2+**；该构建包含 GPL 组件（FFmpeg 等），**不是 LGPL 构建**。
- 本项目（BiliDesk）为 GPLv3，与 GPLv2+ 兼容；分发安装包时需要：
  1. 随包附带 GPLv2 许可证文本；
  2. 提供 mpv / FFmpeg 对应源码的获取方式（上游仓库或构建方源码包）。
- `发布.ps1` 会按实际 DLL 内的版本字符串回填安装包里的 `THIRD-PARTY-NOTICES.txt`，
  所以安装包里的版本说明不会与真正打包的 DLL 漂移。

## 来源

- 构建发布：https://github.com/shinchiro/mpv-winbuild-cmake/releases
- mpv 源码：https://github.com/mpv-player/mpv
- FFmpeg 源码：https://ffmpeg.org
