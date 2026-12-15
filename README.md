<div align="center">

<img src="docs/logo_rounded.png" width="104" alt="BiliDesk 图标">

# BiliDesk

**干净、流畅的哔哩哔哩第三方 Windows 桌面客户端**

*WPF · .NET 10 · libmpv*

<br>

[![Release](https://img.shields.io/github/v/release/kashwan/BiliDesk?style=flat-square)](https://github.com/kashwan/BiliDesk/releases/latest)
[![Platform](https://img.shields.io/badge/Windows-10%2B-0078D4?logo=windows11&logoColor=white&style=flat-square)](#-下载安装)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white&style=flat-square)](#-从源码构建)
[![License](https://img.shields.io/github/license/kashwan/BiliDesk?style=flat-square)](LICENSE)
[![Stars](https://img.shields.io/github/stars/kashwan/BiliDesk?style=flat-square&label=Stars)](https://github.com/kashwan/BiliDesk/stargazers)

[下载](https://github.com/kashwan/BiliDesk/releases/latest) · [功能特性](#-功能特性) · [快捷键](#-快捷键) · [从源码构建](#-从源码构建) · [架构](docs/architecture.md) · [开发与发布](docs/development.md) · [维护说明](docs/maintenance.md)

<br>

<img width="100%" alt="BiliDesk 首页" src="docs/screenshot-home.webp">

</div>

> [!IMPORTANT]
> 本项目为非官方、非商业的开源软件，与哔哩哔哩官方无任何关联；视频内容与版权归哔哩哔哩及各 UP 主所有。

## 🔀 仓库关系

本项目是 [`kashwan/BiliDesk`](https://github.com/kashwan/BiliDesk) 的 `mpv-core` 分支：已移除 VLC，只保留 mpv 播放内核；源码在仓库根目录，不使用原仓库 `main` 的嵌套结构。上游基线、cherry-pick 检查单与分支维护方式见 [`docs/maintenance.md`](docs/maintenance.md)。

## ✨ 功能特性

**播放**

- mpv（libmpv）内核：DASH 音视频双流、最高 4K、HEVC 优先选流；短视频（≤1min）本地合流，下载最高 8K 无损双流（保存位置可改）
- 画质可预选并自动降级、线路跟随服务端或手动指定、免登录 1080P
- 倍速 0.25x–4x（可自定义）；长按 <kbd>→</kbd> / 按住左键进入倍速档位循环，松手还原并记住上次档位
- 全屏 / 铺满窗口 / 窗口置顶（<kbd>T</kbd>）/ 16:9 小窗浮层（拖上边缘移动，<kbd>Esc</kbd> 还原）
- 浏览器式上一个 / 下一个视频（<kbd>Alt</kbd>+<kbd>←</kbd>/<kbd>→</kbd>）；听视频模式
- 进度条雪碧图预览、「N 人正在看」实时刷新；播完页含推荐网格、互动与连播倒计时
- 字幕选轨 / 延迟 ±0.2s / 一键导出 SRT 或 TXT；稍后再看 / 收藏夹「播放全部」与自定义播放顺序；直播断流自动换线重连，不再误报「已播完」

**弹幕**

- 滚动 / 顶部 / 底部全类型，智能屏蔽、彩色开关、区域与外观（透明度 / 字号 / 速度）可调；文字效果四档（重墨〔默认〕/ 描边 / 45°投影 / 关），胶囊底衬默认关
- 点击评论或弹幕里的时间点（`03:45` / `1:02:03`）直接跳转；可发点播弹幕，自己的弹幕带金色描边与「我」徽标
- 直播间弹幕 WebSocket 实时收发（断线重连）、右侧弹幕列表与身份徽章、主播信息与清晰度切换；聊天区 Enter 发送（≤20 字）
- 长视频分段配额：> 2 小时的视频后半段仍有弹幕

**浏览**

- 扫码登录，可保存多个账号一键切换；首页推荐 / 热门 / 影视 / 直播 / 追番与分区浏览、搜索（带联想词）；动态可按关键词筛选
- UP 主主页：投稿 / 图文 / 合集分栏、站内搜索与排序、直达私信；合集可订阅（播放器合集面板同步）
- 评论区图文卡片、@昵称跳转、图片查看器（预览自动升级原图 / 拖动翻页 / 保存复制）；简介与评论里的 B 站视频、番剧、直播链接直接在应用内播放
- 互动消息直达评论、私信分享卡片可直接打开；离线缓存显示封面并可随时终止下载

**个性化**

- 亮 / 暗 / 跟随系统主题与自定义主题色；内置默认字体（抖音美好体 + HarmonyOS Sans SC），也可换系统字体或导入 .ttf/.otf/.ttc，弹幕同字体
- 字号 85%–140%、行距 85%–150%（只放大文字，图标不缩放）；亚克力 / 云母材质
- 快捷键可改绑 / 清空 / 冲突检测 / 恢复默认，鼠标侧键翻页可关或换键；首次启动有 14 页设置向导（设置 → 关于可重开）；托盘常驻，自动更新默认关闭

## 📸 软件预览

<table>
  <tr>
    <td width="50%"><img width="100%" src="docs/preview-home.png" alt="首页推荐"></td>
    <td width="50%"><img width="100%" src="docs/preview-dark.png" alt="深色模式"></td>
  </tr>
  <tr>
    <td align="center"><b>首页推荐</b><br>推荐 / 热门 / 直播 / 追番 分区</td>
    <td align="center"><b>深色模式</b><br>亮色 / 暗色 / 跟随系统</td>
  </tr>
  <tr>
    <td width="50%"><img width="100%" src="docs/preview-search.png" alt="搜索结果"></td>
    <td width="50%"><img width="100%" src="docs/preview-category.png" alt="分区浏览"></td>
  </tr>
  <tr>
    <td align="center"><b>搜索结果</b><br>视频 / 直播间 / 番剧 / UP主</td>
    <td align="center"><b>分区浏览</b><br>全部分区浮层导航</td>
  </tr>
  <tr>
    <td width="50%"><img width="100%" src="docs/preview-dynamic.png" alt="动态"></td>
    <td width="50%"><img width="100%" src="docs/preview-settings.png" alt="应用设置"></td>
  </tr>
  <tr>
    <td align="center"><b>动态</b><br>关注 UP 动态流</td>
    <td align="center"><b>应用设置</b><br>主题 / 字体 / 快捷键</td>
  </tr>
  <tr>
    <td width="50%"><img width="100%" src="docs/preview-player.png" alt="播放器"></td>
    <td width="50%"><img width="100%" src="docs/preview-live.png" alt="直播间"></td>
  </tr>
  <tr>
    <td align="center"><b>播放器</b><br>弹幕 / 清晰度 / 相关信息</td>
    <td align="center"><b>直播间</b><br>实时弹幕 / 主播信息 / 清晰度</td>
  </tr>
</table>


## ⌨️ 快捷键

| 按键 | 功能 |
| :---: | :--- |
| <kbd>Space</kbd> | 播放 / 暂停 |
| <kbd>←</kbd> <kbd>→</kbd> | 快退 / 快进 5 秒（按住 <kbd>Shift</kbd> 为 30 秒；长按 <kbd>→</kbd> 为倍速播放，默认 2x，会记住上次选的档位） |
| <kbd>↑</kbd> <kbd>↓</kbd> | 音量增减（长按倍速期间改为切换 1.5x / 2x / 3x） |
| <kbd>滚轮</kbd> | 音量增减（长按倍速期间改为切换 1.5x / 2x / 3x） |
| <kbd>M</kbd> | 静音切换 |
| <kbd>F</kbd> | 全屏 |
| <kbd>T</kbd> | 窗口置顶切换 |
| <kbd>D</kbd> | 弹幕开关 |
| <kbd>L</kbd> | 点赞 |
| 长按点赞 | 一键三连（点赞 + 投币 2 枚 + 收藏到默认收藏夹） |
| <kbd>U</kbd> | 打开 UP 主主页 |
| <kbd>Alt</kbd>+<kbd>←</kbd> <kbd>→</kbd> | 上一个 / 下一个视频（浏览器式后退 / 前进） |
| <kbd>Esc</kbd> | 返回上一级：播放器里逐级返回（全屏 → 小窗 → 铺满窗口 → 关闭）；主界面在订阅 / 历史 / 收藏 / 稍后再看 / 离线缓存 / 私信 页回到上一级 |
| <kbd>鼠标侧键</kbd> | 默认 后侧键 = 返回上一页、前侧键 = 前进下一页（浏览器式页面历史，导航页之间也能来回）；返回时优先收起动态详情 / 分区面板 / 内嵌的 UP 主主页 / 番剧详情等内层。可在 **设置 → 快捷键 → 鼠标侧键** 关闭或换键 |
| <kbd>中键</kbd> | 全局自动滚动：任意可滚动区域点按/按住进入，偏离锚点越远越快；再点一次退出 |
| <kbd>右键</kbd> | 播放器视频区：铺满窗口 / 收起右侧详情栏（再点还原） |
| <kbd>F5</kbd> | 刷新当前页面（首页 / 动态 / 分区 / 我的 / 历史 / 收藏 / 稍后再看 / 缓存 / 消息） |

> 以上为默认按键，可在 **设置 → 快捷键** 中逐项改绑或清空；鼠标侧键翻页也在那一页单独配置（总开关 + 两个方向各选键），其余鼠标手势（中键自动滚动、长按左键倍速等）保持固定。

## 📥 下载安装

前往 [**Releases**](https://github.com/kashwan/BiliDesk/releases/latest) 获取该分支的 mpv-only 安装包。需要 .NET 10 或更高版本的桌面运行时（安装器会自动检测并引导下载；只装了 .NET 11 也可以直接用）。从 1.9.0 起只提供安装器，不再提供便携版 zip。

## 🧰 从源码构建

需要 Windows 10+ 与 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（x64）。

```powershell
git clone --branch mpv-core https://github.com/kashwan/BiliDesk.git
cd BiliDesk
dotnet build BiliDesk.sln -c Release
```

libmpv 原生库不进仓库（约 122MB）。取包脚本从 shinchiro 的最新稳定构建落
`libmpv/win-x64/libmpv-2.dll` 与 `libmpv-provenance.json`（校验归档 SHA-256 与 DLL 内嵌 commit）；
文件缺失时工程仍可构建，只是播放内核不可用：

```powershell
pwsh -File .github/scripts/fetch-libmpv.ps1
```

取包规则、手工放置与许可见 [`docs/libmpv-build.md`](docs/libmpv-build.md)；
测试、调试开关、实机验证与发布见 [`docs/development.md`](docs/development.md)。

## 📚 文档

| 文档 | 内容 |
| --- | --- |
| [`docs/architecture.md`](docs/architecture.md) | 模块地图、播放数据流、自愈矩阵、已知坑（改播放代码前必读） |
| [`docs/development.md`](docs/development.md) | 构建 / 测试、调试开关与日志、实机验证清单、发布流程 |
| [`docs/maintenance.md`](docs/maintenance.md) | 仓库关系、分支与 tag 清理、cherry-pick 检查单 |
| [`docs/libmpv-build.md`](docs/libmpv-build.md) | libmpv 取包规则、手工放置、许可 |
| [`CHANGELOG.md`](CHANGELOG.md) | 本分支变更记录（按主题，写"为什么"） |

## ⚖️ 许可

本项目基于 [GPL-3.0](LICENSE) 协议开源。
