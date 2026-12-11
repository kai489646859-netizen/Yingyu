<div align="center">

<table>
<tr><td align="center">

### ⚠️ 仓库已迁移

**本仓库停止更新，正式仓库 → [YKT4896/Yingyu](https://github.com/YKT4896/Yingyu)**

最新版本、安装包、更新日志与新功能说明都只在新仓库发布；本仓库仅保留历史发行记录，不再追加发布。

</td></tr>
</table>

<img src="assets/icon.png" width="96" height="96" alt="Yingyu · 映屿">

# Yingyu · 映屿

### 面向 Android 与 Windows 的原生第三方 Emby 影院播放器

基于 MPV 内核，原画直出不转码，带来纯净流畅的跨端观影体验

**沉浸式放映厅 · 液态玻璃质感 · 原画直出不转码 · 蓝光原盘 / STRM · HDR / 杜比视界 · 弹幕与字幕 · 离线缓存 · 多账号管理**

**[📦 GitHub Releases 下载](https://github.com/YKT4896/Yingyu/releases/latest)**　　**[⚡ 国内镜像下载（CNB）](https://cnb.cool/yingyu-player/downloads/-/releases)**

Android 8.0+（手机 / 平板） · Windows 10 / 11（x64） · 免费无广告

[更新日志](CHANGELOG.md) · [主要功能](#-主要功能) · [界面预览](#-界面预览) · [获取与安装](#-获取与安装) · [赞助](#-赞助) · [免责声明](#-免责声明)

</div>

## 🎬 为什么做这个？

接触 Emby 时间不算长，但原生的 Emby 播放器是真的不太合手。后来又换过其他的第三方播放器，还是没能让我满意——一方面这类免费项目更新往往偏慢，另一方面有些问题反馈的人明明不少，却长期没人修。慢慢就觉得，与其一直等别人，不如自己动手做。

我这个人有点强迫症，自己用的软件就得做得让自己舒服。好在现在正是 AI 盛行的时代，一个人也能把脑子里的想法一点点变成现实。于是就有了 **Yingyu · 映屿** —— 一款按自己口味打磨出来的播放器：双端统一 **MPV 原画播放内核** 与沉浸式 **放映厅** 视觉，手机、平板、Windows 上都能获得一致、纯净、流畅的观影体验。

## ✨ 主要功能

- 🎭 **沉浸式放映厅**：双端统一采用纯黑白放映厅视觉与底层硬件加速液态玻璃引擎，支持深浅色主题切换与丝滑 GPU 过渡动效。
- 🎞️ **原画直出不转码**：内置 MPV 播放内核，完整兼容常见封装与编码，支持 **ISO / BDMV 蓝光原盘** 及 **STRM** 直链播放。
- 🌈 **HDR 与画质增强**：支持 HDR10 / HLG / 杜比视界兼容处理，提供可选的 **SDR 增强转 HDR**（含 1080p 蓝光原盘）与手机端 IMAX 动态画幅防误裁。
- ⚡ **流式缓冲与倍速优化**：针对公网高码率与限流直链优化缓冲恢复策略，支持 0.5×–4.0× 倍速播放、高刷屏幕适配及长播直链自动续签。
- 💬 **弹幕与字幕**：支持挂载公共弹幕与自定义外观，支持内封 / 外挂字幕、字幕位置微调、离线翻译及 HDR 字幕亮度保护。
- 🧭 **媒体库与续播**：支持多服务器 / 多账号快速切换与备注管理、全局搜索、随机推荐与跳过片头片尾；同一 Emby 服务器、同一账号下，手机 / 平板 / Windows 的观看进度、已看标记与续播位置自动同步，换设备无缝接续观看。
- 💾 **离线下载与缓存管理**：支持剧集批量离线下载、专属缓存管理仪表盘与磁盘安全余量守护。
- 🔄 **应用内更新**：内置国内镜像加速（CNB）与 GitHub 官方源自动回退，支持正式版与测试版更新检查。

## 📸 界面预览

### Windows 桌面端

| 放映厅首页 | 媒体库 |
| :---: | :---: |
| ![PC 首页](assets/screenshots/pc-home.png) | ![PC 媒体库](assets/screenshots/pc-library.png) |
| **影片详情页** | **随机推荐** |
| ![PC 影片详情页](assets/screenshots/pc-detail.png) | ![PC 随机推荐](assets/screenshots/pc-random.png) |
| **搜索界面** | **搜索结果** |
| ![PC 搜索界面](assets/screenshots/pc-search.png) | ![PC 搜索结果](assets/screenshots/pc-search-results.png) |
| **演员搜索** | |
| ![PC 演员搜索](assets/screenshots/pc-actor-search.png) | ![PC 播放界面](assets/screenshots/pc-playback.png) |

### Android 平板端

![安卓平板首页](assets/screenshots/android-tablet-home.jpg)

![安卓平板播放界面](assets/screenshots/android-tablet-playback.jpg)

### Android 手机端

| 放映厅首页 | 媒体库 | 搜索页面 | 账户界面 |
| :---: | :---: | :---: | :---: |
| ![安卓手机首页](assets/screenshots/android-phone-home.jpg) | ![安卓手机媒体库](assets/screenshots/android-phone-library.jpg) | ![安卓手机搜索页面](assets/screenshots/android-phone-search.jpg) | ![安卓手机账户界面](assets/screenshots/android-phone-account.jpg) |

## 📥 获取与安装

请前往 **[GitHub Releases](https://github.com/YKT4896/Yingyu/releases/latest)** 或 **[CNB 国内镜像](https://cnb.cool/yingyu-player/downloads/-/releases)** 获取最新正式版或测试版安装包（附 `SHA256SUMS.txt` 校验文件）。

**Android（手机 / 平板）**

1. 下载对应版本的 `Yingyu-版本号.apk` 并安装（Android 8.0+，包含 `arm64-v8a / armeabi-v7a / x86_64`）。
2. 使用相同官方签名的旧版本可直接覆盖升级，数据与设置完整保留。

**Windows（x64）**

1. 下载对应版本的 `Yingyu-Setup-x64-版本号.exe` 并运行安装（升级前请先关闭正在运行的映屿，保留原有数据与缓存）。
2. 安装器未购买代码签名证书，若系统提示「Windows 已保护你的电脑」，点击 **更多信息 → 仍要运行** 即可。

**开始使用**

打开映屿，添加你有权访问的 Emby 服务器地址并登录账号，即可浏览媒体库与开始播放。

## 🛠️ 开发工具

本项目在开发与维护过程中使用了以下 AI 工具：

- **Codex**
- **Antigravity**

## 💖 赞助

如果映屿对你有帮助，欢迎通过微信扫描下方赞赏码，自愿支持项目持续维护。感谢你的支持！

<img src="assets/sponsor-qr.png" alt="映屿微信赞赏二维码" width="240" height="240">

## 👤 联系作者

- **作者**：一颗糖
- **邮箱**：[kaixuan489646859@163.com](mailto:kaixuan489646859@163.com)

## ⚖️ 开源协议与免责声明

本项目使用 [GPL-3.0](LICENSE) 开源协议，所含第三方开源组件遵循各自许可证，详见 [第三方通知](THIRD_PARTY_NOTICES.md)、[开源与免责声明](OPEN_SOURCE_AND_DISCLAIMER.md) 及 [隐私说明](PRIVACY.md)。

映屿仅提供独立第三方 Emby 客户端软件，不提供任何服务器、账号、影视、音频、字幕或弹幕资源。请仅连接获准使用的服务，并播放你有权使用的内容。映屿与 Emby、Dolby 及相关权利人无隶属或背书关系；HDR 与杜比视界兼容处理不代表官方认证或原生直通。
