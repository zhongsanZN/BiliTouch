# GitHub 发布约定

从 0.5.1 起，正式发行的附件包括两份 Windows 安装器和两份 Linux（实验性）压缩包。保持 Windows 旧命名，便于已有客户端按架构识别。便携包、校验清单和测试结果留在本地，源码由对应 Git 标签提供。

1. 从 `main` 上干净的发布提交运行 `./发布全平台.ps1`，检查本地 Windows 与 Linux 产物、两份安装器及 Linux 清单。
2. 将提交推送到本仓库，并在本地创建对应的版本标签。用 `--draft` 暂存到 GitHub，脚本检查 Linux 清单中的提交、版本和摘要，以及远端每个附件的大小和 SHA-256。
3. 确认公开时只推送本次标签，核对目标提交后去掉 `--draft` 再运行。公开后旧客户端将从 Latest 获得更新提示。脚本遇到同名不同摘要或多余附件会停止，不会删除已上传的其他文件。

```powershell
$version = "0.5.1"
$sha = git rev-parse --short=8 HEAD
$linux = "artifacts/linux/$version-$sha-$sha"
$opts = @("--version", $version, "--setup", "Publish/BiliTouch-$version-setup.exe",
          "--linux-dir", $linux, "--notes", "docs/release-notes/v$version.md")
git tag -a "v$version" -m "BiliTouch $version"
python Publish/github_release.py @opts --draft

# 确认公开后执行
git push origin "refs/tags/v$version"
python Publish/github_release.py @opts
```

历史版本按原构建日期标注，正式应用版本的已有标签保持不变。更名前 `BiliDesk 1.5.4 touch.2～touch.9` 对应历史编号 `0.0.2～0.0.9`；无法确认匹配源码和安装器的早期记录只保留历史说明，其标签位于 `history/early-builds` 归档分支，不是伪造的旧应用源码。没有原 setup 的版本不使用新代码重制旧安装器。

2026-11-08 补充：0.2.4～0.2.6 仅找到了原始安装器与构建验证，未找到可确认匹配的完整源码快照。此三版采用明确标注的历史构建归档标签，不以当前源码冒充旧版源码；0.2.7 提供当前完整源码标签。发布脚本根据标签是否含应用工程区分源码链接与归档链接，历史归档不设为 Latest。
