# WinUI 播放与卡片回归清单

## 优先验证的使用场景

| 优先级 | 过去的表现或风险 | 本次处理 | 验收方式 |
| --- | --- | --- | --- |
| 高 | 切视频或账号后，旧的投币、三连或收藏结果可能更新新视频 | 校验播放会话和登录周期，限制投币和三连重复提交 | 用模拟响应延迟返回，切片、换号后确认结果不污染当前页。避免用真实账号重复投币 |
| 高 | [#4](https://github.com/zhongsanZN/BiliTouch/issues/4) 旧设备难以避开 AV1 软解 | 设置和播放器菜单都可指定编码。手选时跳过 720P 标准音质的单流捷径 | 同一稿件、同一清晰度分别切换四档，核对实际编码、硬解、暂停、进度、字幕和弹幕。重启后核对偏好 |
| 高 | 选低画质时，接口仅给更高档会直接取到最高档 | 改取最接近上限的可用档位，跳过缺少地址的流 | 仅有 1080P 和 4K 时请求 360P，应命中 1080P。仅 4K 有 AV1 时，选择 4K + HEVC 仍保留 4K，并明确显示实际编码 |
| 高 | 回退封面到达 100% 后又从 95.5% 开始，非标准宽高比还有取景跳变 | 分离视频和封面裁切，末段交叉淡化，回弹从当前值开始 | 鼠标停在原卡片，分别用关闭按钮和下拉关闭。测试竖视频、半屏、跨屏、缩放变化和来源已被回收的情形 |
| 中 | 单行与双行标题导致作者、日期和菜单错位 | 为标题保留 40 DIP，统一视频墙与个人主页的槽高 | 比较同排元数据与按钮的纵坐标。切换字体和窗口宽度，确认下一行不会裁切 |
| 中 | 关注在播只有文字，动态页还需等待最多 20 页关注列表 | 两页共用头像与直播标题，在播请求独立发出 | 有头像、仅有封面、均缺失、重复房间、轮播、注销和无在播都要覆盖 |
| 中 | 推荐、热门、排行榜刷新可能被旧请求覆盖，过滤全部内容后可能一直转圈 | 按刷新序号丢弃旧结果，提供空状态与重试 | 模拟慢网，刷新时滑到底部并再次刷新，检查顺序、重复页和加载提示 |
| 中 | 滚动时重复打开缓存文件，翻页时历史记录整表重绑 | Windows 后台检查图片文件，按 URL 合并请求，历史页增量追加 | 反复滚动进入和离开视口，再按作者筛选并翻页。检查错图、空白和滚动位置。首批 30 条、共 10 页时，列表新增通知由 1650 次降为 300 次，按无过滤且无重试推算 |
| 中 | 快速触控、取消手势、复用容器可能残留缩放和透明度 | 视频和番剧共用按压与释放回弹，互动成功后反馈给对应图标 | 触摸按下后滑走、长按、切页、快速返回。关闭系统动画后检查新增反馈是否停用 |

## 可重复执行的检查

在 WinUI 仓库根目录使用项目的 .NET 10 工具链。每次选择新的输出目录，避免重复读取旧截图和日志。

```powershell
dotnet build BiliTouch.sln -c Debug --no-restore
.\tests\TouchTests\bin\Debug\net10.0-windows\TouchTests.exe --ci
dotnet build BiliTouch.WinUI/BiliTouch.WinUI.csproj -c Release -p:Platform=x64 -r win-x64 --no-restore
$exe = (Get-Item BiliTouch.WinUI/bin/x64/Release/*/win-x64/BiliTouch.exe).FullName
$out = Join-Path $PWD ("artifacts/cards-" + (Get-Date -Format yyyyMMdd-HHmmss))
$env:BILITOUCH_CARD_PROBE = "1"
try {
    $process = Start-Process -FilePath $exe -ArgumentList @("--ui-audit", ('"' + $out + '"')) -WindowStyle Hidden -PassThru -Wait
    if ($process.ExitCode -ne 0) { throw "检查失败，请查看 $out/error.txt" }
    Get-Content (Join-Path $out "cards.txt")
} finally {
    Remove-Item Env:BILITOUCH_CARD_PROBE
}
```

`--ci` 使用本地响应验证普通视频、番剧、编码回退与持久化。实窗检查给出宽窄布局截图、动态在播头像和设置截图，校验关闭动画仅完成一次。它不会逐帧测量显示器实际输出。

## 后续性能验收

1. 针对 [#1](https://github.com/zhongsanZN/BiliTouch/issues/1)、[#2](https://github.com/zhongsanZN/BiliTouch/issues/2)、[#3](https://github.com/zhongsanZN/BiliTouch/issues/3)，分别在 Surface Go、Windows ARM 和常用 x64 设备上对比旧版与新版。固定缩放、刷新率、同一批图片和滚动距离。冷缓存与热缓存各跑五轮，单独记录首次触摸到画面变化的延迟、帧间隔 P95、超过两帧预算的次数和峰值内存。另用同一配置连续打开三个视频，检查手势提示是否重复。
2. 在 UHD 620 或同类老核显上，用同一段有多种编码的 4K 视频记录各档实际流、播放器硬解字段、CPU 和丢帧。自动档沿用固定顺序，设备能力探测和按解码失败自动换编码仍待验证。若 4K 只有 AV1，可手动降一档选择 HEVC 或 AVC。
3. 以高帧率录屏逐帧检查最后 100 毫秒，记录封面中心、四边与卡片的差值。若仅在主窗口移动或列表滚动时复现，优先检查动画开始后目标坐标的变化，再考虑动态重定向。应用回调间隔和弹幕绘制帧率均不能代替桌面实际呈现时间。
