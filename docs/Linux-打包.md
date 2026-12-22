# Linux（实验性）

[在 Linux 桌面上试用](#在-linux-桌面上试用) · [回到项目首页](../README.md)

## 从同一份源码打包

日常 Windows 开发使用 `发布.ps1`。准备发版时，使用 Git 检出对应标签或 WinUI 开发分支。在仓库根目录用 Python 3.11+、.NET 10 SDK 和 PowerShell 运行以下命令。Linux（实验性）适配工程随主线源码提供，不需要单独下载分支。

```powershell
# 只检查源文件和 Uno 适配规则
./发布全平台.ps1 -Check

# 构建 Windows 和 Linux 的 x64 与 ARM64 版本
./发布全平台.ps1

# 已有 Windows 包时单独补构建 Linux
./发布全平台.ps1 -LinuxOnly -Arch all
```

也可以直接运行 `python tools/linux_pair.py --arch all`。打包工具会在临时目录中展开该提交的 WinUI、Core、资源和 Uno 工程。版本读取自 `BiliTouch.WinUI/BiliTouch.WinUI.csproj`。若发生 Patch drift，请核对 Uno 工程中的源码替换规则和 `tools/linux_pair.py` 中的匹配条件。

- 正式包使用已提交的源码。调试时可传 `-Working` 或 `--working` 临时快照未提交的源文件，不会改动暂存区。
- Windows 安装器输出到 `Publish/`，Linux 压缩包和 `manifest-all.json` 位于 `artifacts/linux/<版本>-<主线快照前八位>-<适配提交前八位>/`。清单记录版本、两个平台的源码提交和各包的 SHA-256。单架构构建输出独立的清单。

可在 Bash 下运行 `bash tests/linux-install-smoke.sh`。脚本使用临时 HOME 和模拟文件，覆盖首次安装、原位重跑、升级留存、模拟替换失败、缺文件与符号链接保护。Windows 的 Git Bash 可设置 `MSYS=winsymlinks:lnk` 模拟链接。

## 在 Linux 桌面上试用

选择与系统架构匹配的包。需要 Bash、GNU coreutils、X11 或 XWayland、fontconfig 和系统的 `libmpv.so.2`，内嵌网页还需要 WebKitGTK 4.1。先退出旧版，请把新包解压到独立空目录。以下以 x64 为例。

```bash
dir="$(mktemp -d)" &&
tar -xzf BiliTouch-0.5.1-linux-x64.tar.gz -C "$dir" &&
"$dir/install.sh"
```

安装到当前用户的 `~/.local/share/bilitouch-app`。保留解压目录直到确认安装完成。从桌面菜单或 `~/.local/bin/bilitouch` 启动。也可以直接运行独立目录里的 `bilitouch-run.sh` 试用。Linux 使用手动更新。

升级会打印旧程序目录的备份路径。若替换目录失败，脚本会尝试恢复旧目录。若更新后需要手动退回，退出程序，把当前安装目录改名留存，将打印的旧目录恢复到原安装路径，再执行 `~/.local/share/bilitouch-app/install.sh` 重建入口。这个备份只包含程序文件。测试后按需清理旧目录。
