<div align="center">

<img src="BiliTouch/Assets/app.png" width="88" alt="BiliTouch 图标">

# BiliTouch

**为触摸屏、触控板和鼠标设计的第三方哔哩哔哩客户端**

Windows 10 / 11 · Linux（实验性） · x64 / ARM64

[下载最新版本](https://github.com/zhongsanZN/BiliTouch/releases/latest) · [选择安装包](#下载安装) · [0.5.1 更新说明](https://github.com/zhongsanZN/BiliTouch/blob/feat/v0.4-winui3/docs/release-notes/v0.5.1.md) · [源码](https://github.com/zhongsanZN/BiliTouch/tree/feat/v0.4-winui3) · [反馈问题](https://github.com/zhongsanZN/BiliTouch/issues)

</div>

## 0.5.1 有哪些变化

把搜索留在超级岛上，切回去接着找。打开消息就能看到有未读的栏目，点「查看」可以回到对应评论。再打开看过的视频时，可以选择从上次离开的地方继续。想重看一遍，点进度条上方的「从头播放」就行。

| 把搜索框拖进超级岛 | 在实际设置页里调手势 |
| :---: | :---: |
| ![首页搜索框与超级岛空位同时高亮](docs/guide-island.png) | ![深色模式下聚焦双指横滑、长按加速与音量方向](docs/guide-gestures.png) |

- **第一次打开**　点「带我试试」，跟着六步引导直接调外观、快捷入口、播放布局和手势。随时可从「设置 → 使用入门」再走一遍。
- **超级岛**　按住鼠标右键把视频、动态、页面标题或搜索框拖进空位。空搜索框用来发起新搜索，带关键词的搜索框保留这次查询。在侧栏固定收藏和稍后再看，不占用岛的位置。[了解超级岛](https://github.com/zhongsanZN/BiliTouch/blob/feat/v0.4-winui3/docs/超级岛-WinUI.md)
- **播放与弹幕**　Windows 播放器按显示刷新节奏更新滚动弹幕，改善低帧率视频上的弹幕卡顿。关闭视频、收进岛和重新展开时，画面与两侧任务一起过渡。切换分 P 和画质时保留正确的弹幕与进度。
- **消息与评论**　按栏目刷新未读，私信按会话确认。带定位信息的通知可以打开视频或动态下的原评论和楼中楼。切换视频时清除上一条的评论数。
- **桌面体验**　启动窗口避开任务栏，托盘图标适配系统缩放。右键托盘可直达搜索、稍后再看、设置和已打开的播放器。首页直播增加「关注」入口。
- **网络与滚动**　延续 0.5.0 系列对 Windows 10 封面加载、触控板滚动和超级岛触摸操作的修复，增加图片解析失败时的 IPv4 回退和可选更新镜像。

感谢 [@bgGuo](https://github.com/bgGuo) 在 [PR #5](https://github.com/zhongsanZN/BiliTouch/pull/5) 里加上「从头播放」浮窗和双指轻点菜单，还专门换了台电脑，反复测了续播后往回拖又跳回原处的问题。

## 下载安装

到 [GitHub Releases](https://github.com/zhongsanZN/BiliTouch/releases) 展开对应版本的 **Assets**。也可以直接点击下表中的文件名下载 0.5.1。旧版本的平台支持以各自的附件为准。

| 系统和处理器 | 选择这个文件 |
| :--- | :--- |
| Windows x64 · Intel / AMD | [`BiliTouch-0.5.1-setup.exe`](https://github.com/zhongsanZN/BiliTouch/releases/download/v0.5.1/BiliTouch-0.5.1-setup.exe) |
| Windows ARM64 · 骁龙版 Surface 等 | [`BiliTouch-0.5.1-setup-arm64.exe`](https://github.com/zhongsanZN/BiliTouch/releases/download/v0.5.1/BiliTouch-0.5.1-setup-arm64.exe) |
| Linux（实验性） x64 | [`BiliTouch-0.5.1-linux-x64.tar.gz`](https://github.com/zhongsanZN/BiliTouch/releases/download/v0.5.1/BiliTouch-0.5.1-linux-x64.tar.gz) |
| Linux（实验性） ARM64 | [`BiliTouch-0.5.1-linux-arm64.tar.gz`](https://github.com/zhongsanZN/BiliTouch/releases/download/v0.5.1/BiliTouch-0.5.1-linux-arm64.tar.gz) |

**Windows**　安装包自带 .NET 10、Windows App SDK 与 libmpv，按需离线安装相应架构的 VC++ 运行库。后续可在应用内检查更新。

**Linux（实验性）**　需要 X11 或 XWayland、fontconfig 和系统的 `libmpv.so.2`。内嵌网页还需要 WebKitGTK 4.1。解压到独立目录，运行 `./bilitouch-run.sh` 试用，或运行 `./install.sh` 安装到当前用户。暂用手动更新，窗口、输入法、托盘和视频输出表现取决于桌面环境。[安装、升级和回退](https://github.com/zhongsanZN/BiliTouch/blob/feat/v0.4-winui3/docs/Linux-打包.md)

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

- **视频和直播**　支持 DASH 音视频、分 P、合集、字幕、倍速、听视频、直播弹幕与聊天。画质和音轨取决于片源、账号权限与设备。Windows 版可在播放设置中选择解码方式和实验性画质增强。
- **动态和个人内容**　浏览关注动态、历史、收藏、稍后再看和缓存。搜索支持视频、直播间、番剧与用户。
- **外观**　可调整界面缩放、字体、主题色、明暗模式与装扮。窗口特效取决于系统支持。

[版本记录](https://github.com/zhongsanZN/BiliTouch/blob/feat/v0.4-winui3/docs/RELEASES.md) · [架构说明](https://github.com/zhongsanZN/BiliTouch/blob/feat/v0.4-winui3/docs/ARCHITECTURE.md) · [改动说明](https://github.com/zhongsanZN/BiliTouch/blob/feat/v0.4-winui3/docs/MODIFICATIONS.md) · [上游鸣谢](https://github.com/zhongsanZN/BiliTouch/blob/feat/v0.4-winui3/docs/ACKNOWLEDGEMENTS.md)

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

## 从源码构建

本页所在的 main 保留早期 WPF 工程。当前 Windows 和 Linux 源码都在 [WinUI 开发分支](https://github.com/zhongsanZN/BiliTouch/tree/feat/v0.4-winui3)。复现某一发行版时，请检出该版本的标签。Linux 构建见 [Linux（实验性）](https://github.com/zhongsanZN/BiliTouch/blob/feat/v0.4-winui3/docs/Linux-打包.md)。

构建 Windows 版需要 Windows 10+ 和 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（x64 或 ARM64）。在仓库根目录执行下列命令。

```powershell
dotnet build BiliTouch.WinUI/BiliTouch.WinUI.csproj -c Release -p:Platform=x64 -r win-x64
```

WinUI 版从 `../.tools/libmpv/win-x64/` 或 `../.tools/libmpv/win-arm64/` 读取 `libmpv-2.dll`。在仓库根目录运行 `./发布.ps1 -Arch all -SkipPortable` 可用 Inno Setup 构建两份 Windows 安装器。首次打包会从 Microsoft 下载相应架构的 VC++ 运行库并检查数字签名。也可提前放入 `Publish/redist/`，文件名为 `vc_redist.x64.exe` 和 `vc_redist.arm64.exe`。

## 来源与许可

BiliTouch 由中三独立维护，基于 ABing（ABING1111）的 [BiliDesk](https://github.com/ABING1111/BiliDesk) 开发，保留上游署名与 [GPL-3.0](LICENSE) 许可。上游贡献与本分支改动分别记录在 [鸣谢](https://github.com/zhongsanZN/BiliTouch/blob/feat/v0.4-winui3/docs/ACKNOWLEDGEMENTS.md)、[NOTICE](NOTICE) 和 [改动说明](https://github.com/zhongsanZN/BiliTouch/blob/feat/v0.4-winui3/docs/MODIFICATIONS.md)。字体、依赖和美术资源遵循各自的许可或权利说明。

本项目为非官方、非商业的第三方客户端，与哔哩哔哩官方无关联，平台内容权利归相应权利人所有。
