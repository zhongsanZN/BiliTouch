<div align="center">

<img src="BiliTouch/Assets/app.png" width="88" alt="BiliTouch 图标">

# BiliTouch

**为触摸屏、触控板和鼠标设计的第三方哔哩哔哩客户端**

Windows 10 / 11 · Linux（实验性） · x64 / ARM64

[下载最新版本](https://github.com/zhongsanZN/BiliTouch/releases/latest) · [选择安装包](#下载安装) · [0.5.4 更新说明](docs/release-notes/v0.5.4.md) · [源码](https://github.com/zhongsanZN/BiliTouch/tree/main) · [反馈问题](https://github.com/zhongsanZN/BiliTouch/issues) · [NoAnthropic](NOANTHROPIC.md)

</div>

## 0.5.4 有哪些变化

- **封面预览**　鼠标悬停半秒后自动轮播视频分镜，左右移动即可查看对应时间点。可在设置中关闭。
- **长标题**　简介与动态内完整换行。首页卡片保持底部对齐，鼠标悬停标题或长按卡片即可查看长标题全文。
- **播放与兼容性**　Windows 安装包补齐播放器依赖。新增可自定义快捷键和定点缩放，改进推荐视频连续回退、稍后再看及窗口位置恢复。

[完整 0.5.4 更新说明](docs/release-notes/v0.5.4.md) · [0.5.3 更新说明](docs/release-notes/v0.5.3.md)

## 下载安装

到 [GitHub Releases](https://github.com/zhongsanZN/BiliTouch/releases) 展开对应版本的 **Assets**。也可以直接点击下表中的文件名下载 0.5.4。旧版本的平台支持以各自的附件为准。

| 系统和处理器 | 选择这个文件 |
| :--- | :--- |
| Windows x64 · Intel / AMD | [`BiliTouch-0.5.4-setup.exe`](https://github.com/zhongsanZN/BiliTouch/releases/download/v0.5.4/BiliTouch-0.5.4-setup.exe) |
| Windows ARM64 · 骁龙版 Surface 等 | [`BiliTouch-0.5.4-setup-arm64.exe`](https://github.com/zhongsanZN/BiliTouch/releases/download/v0.5.4/BiliTouch-0.5.4-setup-arm64.exe) |
| Linux（实验性） x64 | [`BiliTouch-0.5.4-linux-x64.tar.gz`](https://github.com/zhongsanZN/BiliTouch/releases/download/v0.5.4/BiliTouch-0.5.4-linux-x64.tar.gz) |
| Linux（实验性） ARM64 | [`BiliTouch-0.5.4-linux-arm64.tar.gz`](https://github.com/zhongsanZN/BiliTouch/releases/download/v0.5.4/BiliTouch-0.5.4-linux-arm64.tar.gz) |

**Windows**　安装包自带 .NET 10、Windows App SDK 与 libmpv，按需离线安装相应架构的 VC++ 运行库。后续可在应用内检查更新。

**Linux（实验性）**　需要 X11 或 XWayland、fontconfig 和系统的 `libmpv.so.2`。内嵌网页还需要 WebKitGTK 4.1。解压到独立目录，运行 `./bilitouch-run.sh` 试用，或运行 `./install.sh` 安装到当前用户。暂用手动更新，窗口、输入法、托盘和视频输出表现取决于桌面环境。[安装、升级和回退](docs/Linux-打包.md)

GitHub 自动生成的 Source code 是源码。需要直接运行客户端时，请选择上表里的安装包或压缩包。

## 平板模式与竖屏优化

Windows 平板可以在「设置 → 通用 → 平板模式」选择关闭、自动或始终开启。竖屏时导航移到底部，视频和评论在同一窗口中显示。横屏桌面可以并排看视频和评论，也可以使用网页布局，向下浏览评论时让视频停靠在旁边。

## 触控与手势

| 场景 | 操作 |
| :--- | :--- |
| 触摸屏看视频 | 横滑调整进度，左侧上下滑调亮度，右侧上下滑调音量，长按临时加速，双指轻点打开播放菜单 |
| 触控板 | 双指滚动浏览信息流，在「设置 → 播放」可开启双指横滑调整进度，或反转播放区域的滚动音量方向 |
| 鼠标 | 右键视频卡片打开菜单，按住右键拖入超级岛。滚轮调音量的步长可选 1%、2% 或 5% |
| 评论与收藏 | 点评论图片在栏内查看，长按收藏可选收藏夹，长按点赞可一键三连 |

## 播放与浏览

- **视频和直播**　支持 DASH 音视频、分 P、合集、字幕、倍速、听视频、直播弹幕与聊天。画质和音轨取决于片源、账号权限与设备。Windows 版可在播放设置中选择解码显卡和实验性画质增强。
- **动态和个人内容**　浏览关注动态、历史、收藏、稍后再看和缓存。搜索支持视频、直播间、番剧与用户。
- **外观**　可调整界面缩放、字体、主题色、明暗模式与装扮。窗口特效取决于系统支持。

[版本记录](docs/RELEASES.md) · [架构说明](docs/ARCHITECTURE.md) · [改动说明](docs/MODIFICATIONS.md) · [上游鸣谢](docs/ACKNOWLEDGEMENTS.md)

## 快捷键

| 按键 | 功能 |
| :---: | :--- |
| <kbd>Space</kbd> | 播放／暂停 |
| <kbd>←</kbd> <kbd>→</kbd> | 快退／快进 5 秒，按住 <kbd>Shift</kbd> 为 30 秒 |
| <kbd>↑</kbd> <kbd>↓</kbd> | 音量增减 |
| <kbd>M</kbd> | 静音 |
| <kbd>F</kbd> | 全屏 |
| <kbd>D</kbd> | 弹幕开关 |
| <kbd>L</kbd> | 点赞 |
| <kbd>U</kbd> | UP 主主页 |
| <kbd>Esc</kbd> | 逐级返回 |

在平板上遇到触控延迟、画面卡住或弹幕不顺？可以按[平板卡顿排查手册](docs/handbook/README.md)做一次对照，再把结果贴到对应的 Issue。

## 从源码构建

默认分支 `main` 同时维护 [Windows 客户端](BiliTouch.WinUI/)、[共享核心](BiliTouch.Core/) 和 [Linux（实验性）](BiliTouch.Linux.Uno/)。新 PR 请以 `main` 为目标。要复现已发布的版本，请检出对应标签，例如 [v0.5.4](https://github.com/zhongsanZN/BiliTouch/tree/v0.5.4)。

Windows 开发请在 `BiliTouch.sln` 中选择 `BiliTouch.WinUI` 作为启动项目。`BiliTouch/` 下的 WPF 工程用于兼容性回归，资源也由当前版本复用。Linux 构建见[打包说明](docs/Linux-打包.md)。

构建 Windows 版需要 Windows 10+ 和 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（x64 或 ARM64）。在仓库根目录执行下列命令。

```powershell
dotnet build BiliTouch.WinUI/BiliTouch.WinUI.csproj -c Release -p:Platform=x64 -r win-x64
```

WinUI 版从 `../.tools/libmpv/win-x64/` 或 `../.tools/libmpv/win-arm64/` 读取 `libmpv-2.dll`。在仓库根目录运行 `./发布.ps1 -Arch all -SkipPortable` 可用 Inno Setup 构建两份 Windows 安装器。首次打包会从 Microsoft 下载相应架构的 VC++ 运行库并检查数字签名。也可提前放入 `Publish/redist/`，文件名为 `vc_redist.x64.exe` 和 `vc_redist.arm64.exe`。

## 来源与许可

BiliTouch 由中三独立维护，基于 ABing（ABING1111）的 [BiliDesk](https://github.com/ABING1111/BiliDesk) 开发，保留上游署名与 [GPL-3.0](LICENSE) 许可。上游贡献与本分支改动分别记录在 [鸣谢](docs/ACKNOWLEDGEMENTS.md)、[NOTICE](NOTICE) 和 [改动说明](docs/MODIFICATIONS.md)。字体、依赖和美术资源遵循各自的许可或权利说明。

**[NoAnthropic](NOANTHROPIC.md)**　维护者明确反对 Anthropic 为自身利益采集或使用本项目内容。独立的[平板卡顿排查手册](docs/handbook/README.md)采用 [MITNC-1.0](docs/handbook/LICENSE)，排除 Anthropic。客户端代码的 GPLv3 授权保持不变。

本项目为非官方、非商业的第三方客户端，与哔哩哔哩官方无关联，平台内容权利归相应权利人所有。
