# libmpv 构建来源与许可

播放内核使用 shinchiro 的 Windows 构建（x86-64-v3 / AVX2 版）。下表是本地源码构建的参考版本；发布工作流每次都会检查并使用 shinchiro 最新 Release 的 v3 归档，发布脚本会按实际 DLL 内的版本字符串回填安装包里的 `THIRD-PARTY-NOTICES.txt`，因此 CI 使用最新构建时许可说明不会漂移。

| 项 | 值 |
| --- | --- |
| 包名 | `mpv-dev-x86_64-v3-20261111-git-bcde6b93cc` |
| mpv 版本 | `v0.42.0-38-gbcde6b93c` |
| FFmpeg 版本 | `N-128766-gcd4e96eb3` |
| 架构 | x86-64-v3（AVX2 / BMI2 / FMA 等指令集，需 CPU 支持） |
| 运行时文件 | `libmpv-2.dll`（121,789,952 字节；以当前工作区文件为准） |
| SHA-256 | `88504ee5560942a955405e99dfb5971368e4cf851321f36565bf2a667271db1b` |
| 本地放置 | `libmpv\win-x64\libmpv-2.dll`（已 gitignore，不入库） |

> 当前工作区 DLL 的版本字符串与上表一致；文件大小/哈希以本表实测值为准。发布工作流下载最新构建时会重写 `发布.ps1` 的期望哈希，并按实际 DLL 回填 `THIRD-PARTY-NOTICES.txt`。
>
> **每个 Release 实际用的是哪一版，以该 Release 附带的 `libmpv-provenance.json` 为准**，
> 不要用本表推断（例如 `v1.9.1-mpv-pre-20261206-4` 用的是
> `mpv v0.42.0-248-g97f1d5071` / `FFmpeg N-129488-g2c28a8c9a`，比本表新）。
> 本表只保证"本地源码构建"这条路径可用。

## 许可

- mpv 本体为 **GPLv2+**；该构建包含 GPL 组件（FFmpeg 等），**不是 LGPL 构建**。
- 本项目（BiliDesk）为 GPLv3，与 GPLv2+ 兼容；分发安装包时需要：
  1. 随包附带 GPLv2 许可证文本；
  2. 提供 mpv / FFmpeg 对应源码的获取方式（上游仓库或构建方源码包）。
- 本地发布脚本按 `发布.ps1` 中的 SHA-256 校验 DLL；CI 会把该值重写为当次下载的 DLL 哈希。

## 来源

- 构建发布：shinchiro 的 `mpv-dev-x86_64-v3-*`（SourceForge: mpv-player-windows）
- mpv 源码：https://github.com/mpv-player/mpv （commit `bcde6b93cc`）
- FFmpeg 源码：https://ffmpeg.org
