# BiliTouch 工程协同指南（AGENTS.md）

> 面向现代强模型与维护者的单一工作入口。**不堆砌繁琐禁令，只沉淀决定上限的架构边界、单一真理源与实证验证方式。**

## 1. 核心工程哲学（Pit of Success）

- **用结构消灭错误，而不是靠文档提醒**：发现一类 Bug 时，优先通过安全默认值、单一物理通道或类型约束让“错误用法写不出来”（例如：`SkinActionIcon` 默认 `Stretch=Uniform`、`ApiClient` 全族仅保留唯一发包口 `SendThrottledAsync`、`AtomicFile` 统一原子写盘）。
- **质疑历史妥协**：遇到带有“暂不支持 / 妥协 / 直接跳过”注释的旧代码时，先审视当初的约束是否已经消失，避免在旧 workaround 上继续打补丁。
- **高内聚体验 + 低耦合实现**：跨页面状态联动走弱引用事件总线 `Svc.UserState`（`UserStateBus`），禁止页面/窗口彼此硬引用；手势/主题/落盘统一走共享基元。
- **不破坏测试反射契约**：`tests/TouchTests` 中有对 `PlayerWindow` 与 `ApiClient` 私有成员的反射验证，重构时优先通过 `partial` 拆分职责，如需改名同步更新对应测试。

## 2. 架构速览（详见 `docs/ARCHITECTURE.md`）

日常开发与 PR 以 `main` 为基线。需要回看特定版本时检出相应标签。

| 层次 | 关键入口与边界 |
| :--- | :--- |
| Windows 客户端 | `BiliTouch.WinUI` 为启动项目。窗口与超级岛在 `MainWindow*.cs`，播放界面在 `Controls/PlayerView*`，播放引擎在 `Playback/`。 |
| 共享逻辑 | `BiliTouch.Core/Services/` 中的 `ApiClient.*`、`UserStateBus` 和设置服务。写入持久化数据时复用 `BiliTouch.Core/Helpers/AtomicFile.cs`。 |
| 输入与手势 | `BiliTouch.WinUI/Helpers/Touch/` 处理横滑、精密触控板和滚动。 |
| Linux（实验性） | `BiliTouch.Linux.Uno/` 复用主线代码。改动共享界面后用 `python tools/linux_pair.py --check --working` 检查适配点。 |
| 旧版宿主 | `BiliTouch/` 保留 WPF 回归宿主和共享资产。`tests/TouchTests` 依赖该宿主，桌面界面需另用 WinUI 验证。 |

## 3. 单一真理源与标准工作流

### 本地离线工具链（外层工作区自带 .NET 10 SDK、NuGet 与 Inno Setup）
```powershell
$env:DOTNET_ROOT = (Resolve-Path "..\.tools\dotnet").Path
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"
# WinUI 资源工具使用标准用户 NuGet 缓存，避免 MakePri 在重定向目录中失败
Remove-Item Env:NUGET_PACKAGES -ErrorAction SilentlyContinue
```

### 构建与一键回归验证（务必在 `BiliTouch` 仓库根目录执行）
```powershell
# Debug / Release 均须保持 0 错误 0 警告
dotnet restore BiliTouch.sln
dotnet build BiliTouch.sln -c Debug --no-restore
dotnet build BiliTouch.sln -c Release --no-restore

# 一键跑全量离线核心回归（含运行期绑定错误监听与离屏像素探针）
.\tests\TouchTests\bin\Debug\net10.0-windows\TouchTests.exe --ci

# 涉及播放器/本地媒体/动态/触控板改动时，补跑对应真实窗口套件：
.\tests\TouchTests\bin\Debug\net10.0-windows\TouchTests.exe --player-lifecycle
.\tests\TouchTests\bin\Debug\net10.0-windows\TouchTests.exe --release033
.\tests\TouchTests\bin\Debug\net10.0-windows\TouchTests.exe --dynamic
.\tests\TouchTests\bin\Debug\net10.0-windows\TouchTests.exe --precision-touchpad
```

### 版本号与打包发布
版本取自 `BiliTouch.WinUI/BiliTouch.WinUI.csproj`。日常按需构建 Windows，准备正式发行时按 [发布约定](Publish/RELEASE_POLICY.md) 从同一份源码生成 Windows 和 Linux（实验性）双架构包。只推送本次发布的标签，保留历史版本和上游标签。

## 4. 验证红线

- **严禁口头验收**：所有修复必须经过编译与实测验证；无法真机实测的边界（如物理触控板手感、特定显卡驱动）须明确标注验证范围。
- **UI 改动查像素与绑定**：不要只凭 XAML 语法正确就认定可见，优先补充 `RenderTargetBitmap` 非空像素断言与 `PresentationTraceSources.DataBindingSource` 零绑定错误断言（见 `tests/TouchTests/Core/AuditFixesTests.cs`）。
- **文档保持精洁**：架构变更更新 `docs/ARCHITECTURE.md`，版本说明放 `docs/release-notes/vX.Y.Z.md`，不在 `docs/` 根目录平铺一次性排障流水账。
