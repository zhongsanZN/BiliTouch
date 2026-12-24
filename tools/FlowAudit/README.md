# 页面首卡离线回归

在仓库根目录执行下面的 PowerShell 命令。使用已配置好的 .NET 10、Windows App SDK 和项目依赖。测试专用构建将 API 传输替换为本地样本，仅用于隔离测试，禁止分发。常规发布不指定这个 targets 文件。

```powershell
$targets = (Resolve-Path tools/FlowAudit/Flow.targets).Path
dotnet publish BiliTouch.WinUI/BiliTouch.WinUI.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 "-p:CustomAfterMicrosoftCommonTargets=$targets" -o artifacts/flow-audit-x64
if ($LASTEXITCODE) { throw "离线测试版编译失败" }
$dir = (New-Item -ItemType Directory ("artifacts/flow-trial-" + [guid]::NewGuid())).FullName
$old = $env:BILITOUCH_CARD_PROBE
try {
    $env:BILITOUCH_CARD_PROBE = '1'
    & ./artifacts/flow-audit-x64/BiliTouch.exe --ui-audit $dir | Out-Null
    if ($LASTEXITCODE) { throw "测试未通过，请检查 $dir" }
    Get-Content "$dir/flows.txt" -ErrorAction Stop
} finally {
    $env:BILITOUCH_CARD_PROBE = $old
}
```

- 从导航调用起，每 16 毫秒检查一次首卡是否已生成且宽高为正。按动态、追番、我的三个场景分别重新计时。其余检查记录的是该场景开始后的累计时间。
- 模拟动态正文等待 120 毫秒，关注名单、个人追番、关系统计各等待 5 秒。检查正文能否先布局、切标签能否共享一次首页请求、刷新时是否重用在途和已完成的名单。
- 关注名单按 11、77、44、55 下发，77、55 有未读。检查默认顺序、改成关注顺序后刷新、时间戳和红点不变时的重排，以及点击 UP 和全已读后的分组。
- 评论详情使用交错时间戳和一个与预览重复的回复。在请求中切换热度，检查去重、正序、同秒按回复 ID 排序、复用已有控件和主评论排序隔离，最后重新打开另一楼确认恢复时间顺序。
- 无真实账号、远端图片或外网延迟。数据能说明请求依赖和界面绑定顺序，不能代表线上用户耗时或显示器呈现时间。
