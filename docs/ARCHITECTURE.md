# BiliTouch 系统架构总览

主分支的 WinUI 3 桌面多任务入口见 [超级岛与共享转场](超级岛-WinUI.md)。下文的 WPF / LibVLC 说明适用于旧宿主。

### 共用界面与播放状态

Windows 使用 WinUI 3 与 libmpv 的 D3D11 输出。Linux（实验性）由 BiliTouch.Linux.Uno 链接界面、Core 和资源，在 Shims 里适配桌面平台与 Skia 输出。[构建和运行](Linux-打包.md)

每个播放器分别记录历史上报节流状态。切换稿件或分 P 先结算旧进度并清理时间轴，新流首帧就绪且账号匹配才允许上报。切画质复用当前分 P 的弹幕。手动定位让未完成的续播请求失效。

### 图标与操作反馈

首页问候和侧栏表情共用 `GreetingPeriod`。Core 的 `BrandMotion` 判断时段与交互冷却，`BrandSignals` 限制自动反馈频率，`MusicPlaybackCue` 结合视频分区和播放状态识别音乐，WinUI 的 `BrandMark` 将侧栏常驻的时段循环动图与短动作分层，操作反馈结束后只清除前景。静音表情跟随播放器的音量提示，入岛表情跟随主窗口侧栏。播放器互动由 `WinUiThemeReactionHost` 选择默认表情或当前装扮，`ActionReaction` 处理列表按钮和评论输入框。[状态与回归场景](qa/首页图标状态机.md) · [本地预览](../tools/brand-preview.html)

### 在线点播、卡片与直播

- `SettingsStore.PreferredVideoCodec` 保存自动、HEVC、AV1 或 AVC。普通视频与番剧共用 `ApiClient.ParseDashPayloadAsync`。先筛选有地址的清晰度，再在同档按偏好选编码。偏好不可用时使用 HEVC、AVC、AV1 的默认顺序。单流和未知编码返回空的 `actualCodec`。实际选流和设备硬解状态分别查看编码菜单与播放统计。
- 播放器切换画质、音质或编码时用当前播放会话和取流序号排除旧响应，交接前读取进度与暂停状态。单次回退保留用户设置。离线文件与本地视频不显示在线换流入口。
- `VideoCardControl.NonCoverHeight` 由两行标题、作者操作行、间距和外边距组成。普通视频墙和个人主页共用该值。虚拟化回收会清除图片地址，重新绑定时按加载代次校验。在 Windows 上，同一 URL 的并发缓存检查和下载共用一个后台任务。
- 首页直播和动态共用 `FollowingLiveStrip`，用头像、封面和姓名首字依次兜底。换号时丢弃上一登录周期内的在播响应。
- 返回动画按封面原图与视频舞台各自的比例裁切。只在来源卡片仍匹配时交接缩放反馈。用环境变量 `BILITOUCH_CARD_PROBE=1` 配合 `--ui-audit <输出目录>` 可在隔离配置下检查布局、回收、两种关闭路径和编码设置。详见[回归清单](qa/WinUI-播放与卡片.md)。

### WinUI 入门与消息

- `MainWindow.Guide.cs` 通过主窗口导航和 `SettingsPage.GuideTarget` 选择真实页面。分页器落位后根据控件坐标在遮罩上开孔，控件仍使用原本的设置和保存逻辑。退出时恢复原页与滚动位置。
- 搜索与页面入口共用 `IslandMotion.Attach`。松开时先确定目标，再撤掉占位和指针捕获，最后把任务提交到选中的位置。收岛时显式传入目标，避免改写下一次入场的来源。
- `CoreMessageUnreadService` 同时驱动侧栏和消息分栏。只在当前分栏首页请求成功后确认相应未读。通知的分页游标与评论 ID 分开保存，视频和动态共用 `FindNoticeThreadAsync` 查找指定评论。

### WinUI 播放合成与托盘

- `MpvSwapChainEngine` 将 `video-timing-offset` 置零，避免 libmpv 在共享渲染线程上提前等待下一帧。活跃滚动弹幕按显示器时钟推进，复用缓存视频纹理。静止画面按需更新，关闭最后一条覆盖内容也要提交一帧。`--ui-audit` 配合 `BILITOUCH_DM_BENCH` 指向本地视频时，`frames.csv` 记录逐次提交和视频更新，`states.csv` 记录暂停、清屏、跳转和恢复后的计数。前者仅反映应用提交时间。
- 返回动画在主窗口临时创建第二个 `SwapChainPanel` 引用原交换链，不接管播放、改变分辨率或回读显存。`CompositionVisualSurface` 单独镜像播放器外围界面。完成、取消和超时共用 `StopReturnMorph` 解绑，之后再回收或隐藏播放会话。
- `WinUiTrayService` 处理 Shell 图标注册、任务栏重建和缩放变更。`TrayMenuWindow` 独立测量菜单和屏幕工作区，关闭菜单与恢复主窗口分开。`BILITOUCH_TRAY_AUDIT=1` 配合 `--ui-audit` 验证显示和隐藏两种情况。

> 技术栈：**WPF · .NET 10 (`net10.0-windows` / x64) · LibVLC 3.0.24 · Direct3D11/D3D9 合成 · WebView2**

## 1. 顶层分层

```
BiliTouch/
├── Models/          领域模型、动态解析/排序纯逻辑（零 UI 依赖）
├── Services/        网络传输(ApiClient.*)、会话/设置/下载/播放调度、全站状态总线(UserStateBus)
├── Helpers/         输入与横滑物理、视觉树/原子写盘/主题与皮肤、GPU 呈现与混流(DashRemuxer)
├── ViewModels/      各页面 MVVM 状态与异步加载（通过 Svc.UserState 弱订阅联动）
├── Views/
│   ├── Windows/     PlayerWindow.* / LiveRoomWindow.* / BrowserWindow / CoinWindow
│   ├── Pages/       Home / Follow / Mine / Messages / Search / Settings / Article / DynamicDetail / StarParty
│   └── Controls/    VideoCard / DynamicFeedCard / EmotePickerPanel / CommentText
└── Themes/          Colors.{Light,Dark}.xaml / Icons.xaml(冻结矢量) / Styles.xaml
```

## 2. 核心架构不变量（Pit of Success）

### 2.1 网络与风控传输核（`Services/ApiClient.*.cs`）
- **单一发包物理通道**：所有 API 请求均经 `ApiClient.SendThrottledAsync(request, ct, expectedAccount)` 发出；全族仅保留此唯一 1 处底层 `_http.SendAsync` 调用。
- **并发与风控一致性**：全局 `ApiRateLimiter` 令牌桶在命中 `-412` 冷静期时暂停补充防解封踩踏；`_wbiGate` / `_buvidGate` / `_writeReadyGate` 串行化冷启动签名与指纹预热；`expectedAccount` 在限速排队后二次核验当前账号，彻底杜绝切换/退出账号期间的跨账号串写。
- **按域解耦**：`ApiClient.cs` 专注传输、签名与 JSON 基元，其余业务拆分为 `Feed` / `PlayUrl` / `Dynamic` / `Search` / `Comments` / `UserLibrary` / `Live` / `Message` / `Publish` 九个独立领域文件。

### 2.2 全站状态联动（`Services/UserStateBus.cs`）
- 通过 `Svc.UserState` 提供弱引用、UI 线程自动派发的领域事件通道：`FollowChanged`、`FavoriteChanged`、`WatchLaterChanged`、`HistoryRecorded`、`DynamicPublished`、`DynamicMutated`。
- 播放器、直播间、UP 主空间、首页/动态卡片只需发布事件，所有已缓存的页面与 ViewModel 自动同步状态或标脏刷新，消除页面间直接耦合与内存泄漏。

### 2.3 播放器架构（`Views/Windows/PlayerWindow.*.cs`）
- **职责拆分**：
  - `PlayerWindow.xaml.cs`：窗口生命周期、媒体状态契约（`PerMediaStateFields` / `PersistentFields` + Debug 自动覆盖度检查）、统一复位 `ResetForNewMedia()` 与资源清理 `OnClosed()`。
  - `PlayerWindow.Playback.cs`：在线起播链、离线缓存起播及后台无感在线增强（`LoadOfflineOnlineContextAsync`——联网时在后台静默加载评论与弹幕，绝不阻塞或干扰本地播放）、短视频本地合流、EOF 尾段纯视频单流收尾。
  - `PlayerWindow.SeekWatchdog.cs`：Seek 确认看门狗、尾部进度外推、音频自愈、Seek 静音与长按 2x 倍速。
  - `PlayerWindow.Quality.cs` / `ListenMode.cs` / `FullscreenChrome.cs` / `InputAndPopups.cs` / `Danmaku.cs` / `Comments.cs` / `Actions.cs` / `Recovery.cs` / `SeamlessMorph.cs` / `WebLayout.cs` / `Host.cs`。
- **双呈现路径与单窗口双宿主内嵌**：支持传统原生 `HwndHost` 与低开销 `vmem`（`GpuVideoPresenter` D3D11→D3D9 共享纹理零拷贝合成）；支持按显卡偏好选择硬件解码与厂商超分；桌面竖屏视频提供可选并排优化（左视频 + 右评论 + 最右信息栏）；平板竖屏态（`Responsive.Posture == TabletPortrait`）通过单树双宿主将 `PlayerWindow.RootGrid` 与 `LiveRoomWindow.Root` 直接挂载到 `MainWindow.EmbeddedPlayerHost` 实现单窗口安卓式三段播放与全屏半屏评论抽屉。

### 2.4 输入、横滑、响应式姿态与渲染统一基元
- **触屏与触控笔**：在 WPF 初始化前启用 `WM_POINTER` 输入栈（`EnablePointerSupport=true`）。手势坐标统一读取系统已完成屏幕旋转与 DPI 变换的 `GetTouchPoint` / `GetPosition`（禁止对 `PointerStylusDevice` 调用未旋转原始 HID 坐标的 `GetStylusPoints`）；手指触屏仅走 `PreviewTouch*` 路由，触笔处理入口显式跳过 `TabletDeviceType.Touch`，标准控件仍可接收框架生成的兼容点击。
- **响应式宽度与平板姿态**：`Helpers/Responsive.cs` 维护窗口级 `WidthClass` 与正交 `LayoutPosture`（`Desktop` / `TabletPortrait`，默认关闭，带宽高比与宽度迟滞防抖，`DeviceProfile` 识别 Surface 一次性引导），驱动 `MainWindow` 底部导航壳、两列卡片墙及各页面竖屏重排；`FluentWindow` 监听 `DisplaySettingsChanged` 响应平板物理旋转。
- **横滑统一内核**：`Helpers/IHorizontalSwipeHost.cs` 统一主窗口触控板/横向滚轮路由；`Helpers/HorizontalSwipePhysics.cs` 提供全站唯一的非线性橡胶阻尼、3/8 切页阈值与冻结 `CubicEase` 曲线。
- **安全与可靠性基元**：
  - `Helpers/AtomicFile.cs`：唯一临时文件 + 原子覆盖重命名，用于会话、设置、封面缓存、混流与离线下载。
  - `Helpers/VisualTreeUtil.cs`：统一兼容 `Visual` 与 `ContentElement`（`Run`/`Hyperlink`）的树遍历。
  - `Helpers/SkinActionIcon.cs`：静态构造覆写 `Stretch` 默认值为 `Stretch.Uniform`，全局 `Icons.xaml` 矢量统一 `po:Freeze="True"`，皮肤资源异常时自动回退原生矢量。
  - `Views/FluentWindow.cs`：无边框窗口圆角、云母/亚克力统一调度、最大化安全边距及按目标显示器真实 DPI 裁剪初始尺寸。

## 3. 测试与自检体系（`tests/TouchTests`）

- **分层目录**（已纳入 `BiliTouch.sln`，一次构建同时校验主工程与测试工程）：
  - `Core/`：核心架构不变量、账号/风控隔离与离线 CI 回归套件；
  - `Suites/`：窗口/布局/手势/动效/主题/播放体验专项回归套件；
  - `Releases/`：历史发版定向防回退套件；
  - `Probes/`：诊断与抓帧探针工具（非默认 CI）。
- `--ci`：一键运行全部核心离线回归套件（基础账号隔离、限速单通道、全仓审计与运行时健康探针、未读同步、解码与缓冲、弹幕过滤与恢复、更新回退、VSR、上游稳定性同步、动态排序、版本契约）。
- **运行时自检探针（`Core/AuditFixesTests.cs`）**：
  - 唯一 `_http.SendAsync` 发包口结构断言；
  - `RenderTargetBitmap` 离屏渲染像素探针（防图标画偏/隐身）；
  - `PresentationTraceSources.DataBindingSource` 静默绑定错误零容忍监听。
