# BiliTouch v0.4.0（WinUI 3 + libmpv D3D11 + Win2D）全量迁移说明

> 开发分支：`feat/v0.4-winui3`（独立工作树 `BiliTouch-v04/`，与 `main` 分支完全隔离）。

## 1. 架构分层

```text
BiliTouch-v04/
├── BiliTouch.Core/        纯 .NET 10 共享核心（0 WPF / 0 WinUI 依赖）
│   ├── CoreHost.cs        宿主桥接（IUiDispatcher / ErrorReporter / GetPrimaryScreenSize / Settings 回调）
│   ├── CoreSvc.cs         共享业务单例（Api / Session / Settings / UserState / Cdn / Passport / SponsorBlock / HistorySync）
│   ├── Models/            全套领域模型（8 文件，100% 复用）
│   ├── Services/          16 域 ApiClient.* + CorePartitionCatalog + CoreLiveDanmakuClient + CoreMessageUnreadService + CoreFilterService + CoreOfflineDownloadService + CoreUpdateService
│   ├── Helpers/           AtomicFile / DashRemuxer / DanmakuParser / DanmakuMotion / DanmakuKeywordFilter / SubtitleParser / QrCode 等
│   └── Playback/          IPlaybackEngine 抽象 + DanmakuEngine 无 UI 120Hz 防追尾弹幕调度器
├── BiliTouch/             旧版 WPF 宿主（引用 BiliTouch.Core，继续通过全量 TouchTests --ci 回归）
└── BiliTouch.WinUI/       新版 v0.4.0 全量 WinUI 3 客户端（.NET 10 · Unpackaged · WindowsAppSDKSelfContained=true · x64/ARM64）
    ├── Playback/          LibMpvNative + MpvSwapChainEngine（原生 D3D11）+ D3D11DanmakuCompositor（同 SwapChain Win2D 弹幕/字幕直绘）
    ├── Services/          WinUiThemeManager（深浅/云母/亚克力/品牌色/字体/星动派对与影之刃零装扮）+ WinUiImageCache + AppShell
    ├── Controls/          VideoCardControl / BangumiCardControl / VideoWallControl / DynamicCardControl / CommentItemControl / PlayerView
    ├── Pages/             HomePage(5 Tab) / FollowPage / MinePage(5 Tab) / MessagesPage(4 Tab) / SearchPage / RegionPage / UserSpacePage / UserRelationsPage / BangumiPage / DynamicDetailPage / ArticlePage / SettingsPage(6 Tab)
    └── Windows/           PlayerWindow / LiveRoomWindow / LoginWindow(扫码) / ImagePreviewWindow / BrowserWindow / DynamicPublishWindow
```

## 2. 弹幕不可见根因与同 SwapChain 单通道合成方案

- **根因**：旧 PoC 将 Win2D `CanvasAnimatedControl`（本质是第二个独立 `SwapChainPanel`）叠放在 `VideoSwapChainPanel` 上方，WinUI 3 双 `SwapChainPanel` 透明通道叠层存在 Z-Order/Alpha 合成丢失，且页面切换触发 `Unloaded` 会销毁画布；此外异步加载线上弹幕时间轴重置游标至 0 与暂停态 `_liveClock` 停摆也会导致弹幕不可见。
- **根治方案**：实现 `D3D11DanmakuCompositor` 并直接绑定到 `MpvSwapChainEngine` 的**同一个 `ID3D11Device` 与同一个 `IDXGISwapChain1`**：
  1. `libmpv` 将 `d3d11va` 零拷贝硬解帧渲染到 VRAM 缓存纹理 `_videoCacheTex`；
  2. 每帧先 GPU `CopyResource(backBuffer, _videoCacheTex)`，再用 Win2D `CanvasRenderTarget.CreateFromDirect3D11Surface` 零拷贝包裹 `backBuffer` 直接绘制 DirectWrite 描边弹幕、自发弹幕粉框及 CC/AI 字幕，随后 `Present()`；
  3. 即使视频是 24fps 动画或处于暂停态，只要有活跃弹幕，渲染线程依然可以按高刷节奏独立重绘，彻底杜绝双 SwapChain 透明覆盖问题并支持 `--poc-smoke` 像素级回读验证。

## 3. 老用户 v0.3.x → v0.4.0 无感自动升级设计

详见 [Publish/installer-v04.iss](../Publish/installer-v04.iss)：
1. 保留完全一致的 `AppId`（`{F4A7C086-EF18-4BD6-B709-C75A83B62D91}`）与 `%LocalAppData%\BiliTouch` 数据目录（登录态、设置、缓存索引 100% 继承）。
2. `WindowsAppSDKSelfContained=true` 内置 WinUI 3 运行库，并在发布时裁剪未使用的 `onnxruntime.dll` / `DirectML.dll` / AI 投影与多余语言包；安装器 `[InstallDelete]` 自动清理旧版 `libvlc/` 与 `Direct3D9` 残留，并支持缺失架构的 `vc_redist` 静默补齐。

## 4. 构建说明

WinUI 3 的 `XamlCompiler.exe` (net472) 需在标准 `%USERPROFILE%\.nuget\packages`（`Zone: MyComputer`）下运行；构建 `BiliTouch.WinUI` 前请勿将 `NUGET_PACKAGES` 重定向到含中文路径的目录。
