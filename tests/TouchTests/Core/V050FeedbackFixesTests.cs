using System;
using System.Collections.Generic;
using System.IO;
using BiliTouch.Helpers;
using BiliTouch.Services;

/// <summary>
/// v0.5.0-fix2 / fix3 用户反馈核心修复回归测试（--v050-fixes，并纳入 --ci）：
/// 1) Win10 全系 / LTSC 2021 封面与图片加载加固：OS Build 策略、VP8+VP8L 双模探针、禁用 DecodePixelType.Logical、
///    BFS 服务端缩略判定、三级网络/解码兜底与封面图床诊断结论；
/// 2) Win10 超级岛图标回退防呆守卫：全仓严禁裸写 "Segoe Fluent Icons" 漏配 "Segoe MDL2 Assets"；
/// 3) 老式笔记本非精密触控板灵敏度过高：WheelScrollPhysics 线性微增量换算、高频 ±120 软阻尼与灵敏度滑块缩放；
/// 4) Win 平板「关闭时最小化到托盘」不生效：WindowButtonsControl WM_CLOSE 单一通道、MainWindow CloseOverride 与标准 NOTIFYICONDATAW 契约。
/// </summary>
internal static class V050FeedbackFixesTests
{
    public static void Run(Action<bool, string> check)
    {
        TestBiliImageUrlCompatibility(check);
        TestImageMagicDetectionAndFallback(check);
        TestWin10ImageHardeningAndDiagnostics(check);
        TestWin10IconFontFallbackGuard(check);
        TestLegacyTouchpadWheelPhysics(check);
        TestWinUiTrayAndCloseContracts(check);
    }

    private static void TestBiliImageUrlCompatibility(Action<bool, string> check)
    {
        // 1. Win10 LTSC 2021 (allowWebp=false)：普通视频封面 .jpg -> @480w.jpg（绝不追加 .webp）
        var videoCover = "http://i0.hdslb.com/bfs/archive/0273629b0a5f9126ea840ac86113d5590f55603b.jpg";
        var ltscCover = BiliImageUrlHelper.NormalizeImageUrl(videoCover, decodeWidth: 480, allowWebp: false);
        check(ltscCover == "https://i0.hdslb.com/bfs/archive/0273629b0a5f9126ea840ac86113d5590f55603b.jpg@480w.jpg",
            "LTSC (no WebP) rewrites video cover to @480w.jpg");

        // 2. 常规 Win10/11 (allowWebp=true)：保持 @480w.webp
        var modernCover = BiliImageUrlHelper.NormalizeImageUrl(videoCover, decodeWidth: 480, allowWebp: true);
        check(modernCover == "https://i0.hdslb.com/bfs/archive/0273629b0a5f9126ea840ac86113d5590f55603b.jpg@480w.webp",
            "Systems with WebP codec keep @480w.webp");

        // 3. 番剧大海报 .png (decodeWidth=360)：LTSC 下转 @480w.jpg 控制体积
        var bangumiPng = "https://i0.hdslb.com/bfs/bangumi/image/38e2a273f528fd01c34f1fc4df0f69c64487efad.png";
        check(BiliImageUrlHelper.NormalizeImageUrl(bangumiPng, decodeWidth: 360, allowWebp: false) == bangumiPng + "@480w.jpg",
            "LTSC rewrites large bangumi PNG poster to compact @480w.jpg");

        // 4. 透明表情 / 头像小图 .png (decodeWidth<=180 或 /bfs/emote/)：LTSC 下保留 .png 防止透明变黑底
        var emotePng = "https://i0.hdslb.com/bfs/emote/3087d273a78ccaff4bb1e9972e2ba2a7583c9f11.png";
        check(BiliImageUrlHelper.NormalizeImageUrl(emotePng, decodeWidth: 120, allowWebp: false) == emotePng + "@160w.png",
            "LTSC preserves .png alpha for small emote icons");
        var facePng = "https://i0.hdslb.com/bfs/face/demo.png";
        check(BiliImageUrlHelper.NormalizeImageUrl(facePng, decodeWidth: 96, allowWebp: false) == facePng + "@160w.png",
            "LTSC preserves .png alpha for small PNG avatars");

        // 5. GIF 动图永不追加静态转码后缀
        var gifUrl = "https://i0.hdslb.com/bfs/emote/anim.gif";
        check(BiliImageUrlHelper.NormalizeImageUrl(gifUrl, decodeWidth: 120, allowWebp: false) == gifUrl,
            "Animated GIF stays untouched");

        // 6. 原始 URL 已自带 @...webp / @...avif：不支持时替换为兼容格式
        var preWebp = "https://i0.hdslb.com/bfs/archive/demo.jpg@672w_378h_1c.webp";
        check(BiliImageUrlHelper.NormalizeImageUrl(preWebp, decodeWidth: 480, allowWebp: false) ==
              "https://i0.hdslb.com/bfs/archive/demo.jpg@672w_378h_1c.jpg",
            "LTSC converts pre-existing @...webp suffix to .jpg");
        var preAvif = "https://i0.hdslb.com/bfs/archive/demo.jpg@672w_378h_1c.avif";
        check(BiliImageUrlHelper.NormalizeImageUrl(preAvif, decodeWidth: 480, allowWebp: true, allowAvif: false) ==
              "https://i0.hdslb.com/bfs/archive/demo.jpg@672w_378h_1c.jpg",
            "Unsupported @...avif suffix converted to .jpg even when WebP is available");

        // 7. 原图预览 (decodeWidth=0) 若源文件本身就是 .webp / .avif：在 LTSC 下用 BFS @.jpg 转码
        var rawWebp = "https://i0.hdslb.com/bfs/new_dyn/demo.webp";
        check(BiliImageUrlHelper.NormalizeImageUrl(rawWebp, decodeWidth: 0, allowWebp: false) == rawWebp + "@.jpg",
            "LTSC transcodes raw BFS .webp in full-size preview via @.jpg");

        // 8. Query 字符串不得被 @480w.jpg 破坏
        var withQuery = "https://i0.hdslb.com/bfs/archive/demo.jpg?foo=1";
        check(BiliImageUrlHelper.NormalizeImageUrl(withQuery, decodeWidth: 480, allowWebp: false) ==
              "https://i0.hdslb.com/bfs/archive/demo.jpg@480w.jpg?foo=1",
            "Query string preserved after BFS @ suffix insertion");

        // 9. 缓存扩展名提取以路径末段为准，不被原文件名中的 .png/.webp 误导
        check(BiliImageUrlHelper.ResolveCacheExtension(bangumiPng + "@480w.jpg") == ".jpg",
            "Cache extension resolves .jpg for .png@480w.jpg");
        check(BiliImageUrlHelper.ResolveCacheExtension(rawWebp + "@480w.jpg") == ".jpg",
            "Cache extension resolves .jpg for .webp@480w.jpg");
        check(BiliImageUrlHelper.ResolveCacheExtension(emotePng + "@160w.png?v=2") == ".png",
            "Cache extension resolves .png ignoring query string");
    }

    private static void TestImageMagicDetectionAndFallback(Action<bool, string> check)
    {
        check(BiliImageUrlHelper.DetectFormat(BiliImageUrlHelper.MinimalValidWebpBytes) == ImageBytesFormat.Webp,
            "MinimalValidWebpBytes recognized as WebP");
        check(BiliImageUrlHelper.DetectFormat(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0, 0, 0, 0, 0, 0 }) == ImageBytesFormat.Jpeg,
            "JPEG magic detected");
        check(BiliImageUrlHelper.DetectFormat(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0 }) == ImageBytesFormat.Png,
            "PNG magic detected");
        check(BiliImageUrlHelper.DetectFormat("GIF89a123456"u8) == ImageBytesFormat.Gif,
            "GIF89a magic detected");
        check(BiliImageUrlHelper.DetectFormat(new byte[] { 0, 0, 0, 0x1C, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'a', (byte)'v', (byte)'i', (byte)'f' }) == ImageBytesFormat.Avif,
            "AVIF ftypavif magic detected");
        check(BiliImageUrlHelper.DetectFormat("<html>403 Forbidden</html>"u8) == ImageBytesFormat.Unknown,
            "HTML error response rejected as Unknown format");

        check(BiliImageUrlHelper.IsSupportedFormat(ImageBytesFormat.Jpeg, supportsWebp: false)
              && !BiliImageUrlHelper.IsSupportedFormat(ImageBytesFormat.Webp, supportsWebp: false)
              && BiliImageUrlHelper.IsSupportedFormat(ImageBytesFormat.Webp, supportsWebp: true)
              && !BiliImageUrlHelper.IsSupportedFormat(ImageBytesFormat.Unknown, supportsWebp: true),
            "Format support matrix matches WIC capabilities");

        // 裸 .jpg URL 实际下载到 WebP 字节时的 BFS 强制转码回退
        var bareJpg = "https://i0.hdslb.com/bfs/archive/disguised.jpg";
        check(BiliImageUrlHelper.BuildCompatibleFallbackUrl(bareJpg, decodeWidth: 0) == bareJpg + "@.jpg",
            "Bare BFS .jpg disguised as WebP falls back to @.jpg");
        check(BiliImageUrlHelper.BuildCompatibleFallbackUrl(bareJpg + "@480w.webp", decodeWidth: 480) == bareJpg + "@480w.jpg",
            "Failed @480w.webp falls back to @480w.jpg");
        check(BiliImageUrlHelper.BuildCompatibleFallbackUrl(bareJpg + "@480w.jpg", decodeWidth: 480) == bareJpg,
            "Failed @480w.jpg falls back to original .jpg");
    }

    private static void TestWin10ImageHardeningAndDiagnostics(Action<bool, string> check)
    {
        // 1. 双模 WebP 探针字节（VP8L 无损 + VP8 有损）均被正确识别为 WebP
        check(BiliImageUrlHelper.DetectFormat(BiliImageUrlHelper.MinimalValidLossyWebpBytes) == ImageBytesFormat.Webp
              && BiliImageUrlHelper.MinimalValidLossyWebpBytes.Length == 60,
            "MinimalValidLossyWebpBytes (60B VP8) recognized as WebP");

        // 2. Win10 Build 策略：17763 / 19044 (LTSC 2021) / 19045 默认关闭 WebP；Win11 22000 / 26100 放行探测
        check(BiliImageUrlHelper.ShouldDefaultDisableWebpForOsBuild(19044),
            "Win10 LTSC 2021 (19044) disables WebP by default");
        check(BiliImageUrlHelper.ShouldDefaultDisableWebpForOsBuild(19045),
            "Win10 22H2 (19045) disables WebP by default");
        check(BiliImageUrlHelper.ShouldDefaultDisableWebpForOsBuild(17763),
            "Win10 LTSC 2019 (17763) disables WebP by default");
        check(!BiliImageUrlHelper.ShouldDefaultDisableWebpForOsBuild(22000)
              && !BiliImageUrlHelper.ShouldDefaultDisableWebpForOsBuild(26100)
              && !BiliImageUrlHelper.ShouldDefaultDisableWebpForOsBuild(0),
            "Win11 (22000/26100) and unknown build 0 do not force-disable WebP");

        // 3. BFS 服务端已缩略地址判定（免传 DecodePixelWidth，走本地皮肤图同款解码快路）
        check(BiliImageUrlHelper.IsServerDownscaledBfsUrl("https://i0.hdslb.com/bfs/archive/demo.jpg@480w.jpg"),
            "BFS @480w.jpg detected as server-downscaled");
        check(BiliImageUrlHelper.IsServerDownscaledBfsUrl("https://i0.hdslb.com/bfs/emote/a.png@160w.png?v=1"),
            "BFS @160w.png with query detected as server-downscaled");
        check(BiliImageUrlHelper.IsServerDownscaledBfsUrl("https://i0.hdslb.com/bfs/archive/demo.jpg@672w_378h_1c.jpg"),
            "BFS @672w_378h_1c.jpg detected as server-downscaled");
        check(!BiliImageUrlHelper.IsServerDownscaledBfsUrl("https://i0.hdslb.com/bfs/archive/demo.jpg"),
            "Bare BFS original .jpg is not server-downscaled");
        check(!BiliImageUrlHelper.IsServerDownscaledBfsUrl("https://i0.hdslb.com/bfs/archive/demo.webp@.jpg"),
            "BFS transcode-only @.jpg without width is not server-downscaled");
        check(!BiliImageUrlHelper.IsServerDownscaledBfsUrl("https://i0.hdslb.com/bfs/archive/demo.jpg@2048w.jpg"),
            "Oversized @2048w.jpg still allows local DecodePixelWidth cap");
        check(!BiliImageUrlHelper.IsServerDownscaledBfsUrl("https://example.com/a@480w.jpg"),
            "Non-BFS host is not treated as BFS server-downscaled");

        // 4. 封面图床诊断结论验证 & DoH IPv4 解析/Fake-IP 过滤
        var dohJson = """{"Status":0,"Answer":[{"name":"i0.hdslb.com","type":5,"data":"cdn.example."},{"name":"i0.hdslb.com","type":1,"data":"198.18.1.117"},{"name":"i0.hdslb.com","type":1,"data":"127.0.0.1"},{"name":"i0.hdslb.com","type":1,"data":"163.142.155.21"},{"name":"i0.hdslb.com","type":1,"data":"183.3.203.14"}]}""";
        var dohIps = NetworkSocketHelper.ParseDohIpv4Answers(dohJson);
        check(dohIps.Length == 2 && dohIps[0].ToString() == "163.142.155.21" && dohIps[1].ToString() == "183.3.203.14",
            $"ParseDohIpv4Answers filters Fake-IP/loopback/CNAME and keeps public IPv4 (count={dohIps.Length})");
        check(NetworkSocketHelper.IsClashFakeIp(System.Net.IPAddress.Parse("198.18.1.117"))
              && !NetworkSocketHelper.IsClashFakeIp(System.Net.IPAddress.Parse("163.142.155.21")),
            "IsClashFakeIp distinguishes Clash 198.18.x.x from public IPv4");

        // 5. 更新镜像端点排序与强制 SHA-256 安全守卫
        check(CoreUpdateService.NormalizeMirrorPrefix("https://ghfast.top") == "https://ghfast.top/"
              && CoreUpdateService.NormalizeMirrorPrefix("http://insecure.example") == null,
            "NormalizeMirrorPrefix accepts https:// and rejects non-https URLs");
        var dummySha = new string('a', 64);
        var infoWithSha = new CoreUpdateInfo(new Version(0, 5, 0), "v0.5.0-fix4", "t", "n",
            "https://github.com/zhongsanZN/BiliTouch/releases/tag/v0.5.0-fix4",
            "https://github.com/zhongsanZN/BiliTouch/releases/download/v0.5.0-fix4/BiliTouch-0.5.0-fix4-setup.exe",
            70_000_000, dummySha, 12345);
        var mirrorFirst = CoreUpdateService.BuildDownloadEndpoints(infoWithSha, preferMirror: true);
        var directFirst = CoreUpdateService.BuildDownloadEndpoints(infoWithSha, preferMirror: false);
        check(mirrorFirst[0].Url.StartsWith("https://ghfast.top/https://github.com/", StringComparison.Ordinal)
              && mirrorFirst[mirrorFirst.Count - 2].Url == infoWithSha.SetupUrl,
            "preferMirror=true puts verified mirror first and retains GitHub direct fallback");
        check(directFirst[0].Url == infoWithSha.SetupUrl
              && directFirst[directFirst.Count - 1].Url.StartsWith("https://gh-proxy.com/", StringComparison.Ordinal),
            "preferMirror=false puts GitHub direct first and retains mirror fallback");
        var infoNoSha = infoWithSha with { SetupSha256 = null };
        var noShaEndpoints = CoreUpdateService.BuildDownloadEndpoints(infoNoSha, preferMirror: true);
        check(noShaEndpoints.Count == 2 && noShaEndpoints[0].Url == infoNoSha.SetupUrl,
            "Legacy release without SHA-256 refuses untrusted mirrors even when preferMirror=true");

        var imgFailChecks = new List<DiagnosticCheckItem>
        {
            new("net", "本机网络与代理", DiagnosticStatus.Pass, 5, "正常"),
            new("dns", "DNS", DiagnosticStatus.Pass, 12, "正常"),
            new("api", "主站 API", DiagnosticStatus.Pass, 45, "正常"),
            new("spi", "设备指纹", DiagnosticStatus.Pass, 30, "正常"),
            new("imgcdn", "封面图床 (hdslb.com)", DiagnosticStatus.Fail, 500, "封面图床连接失败", Suggestion: "检查代理分流"),
            new("cdn", "视频 CDN", DiagnosticStatus.Pass, 80, "正常")
        };
        var imgConclusion = NetworkDiagnosticService.BuildConclusion(imgFailChecks, null);
        check(imgConclusion.Title == "主站正常 · 封面图床异常",
            $"Cover CDN failure produces dedicated diagnostic title (actual={imgConclusion.Title})");

        var covers = new CoverDiagnostics();
        check(covers.Snapshot().Status == DiagnosticStatus.Info, "no samples do not prove cover loading works");
        const string sample = "https://i2.hdslb.com/bfs/archive/private.jpg?token=secret";
        using (var stale = covers.Begin(sample)) stale.Note("过期请求");
        using (var failed = covers.Begin(sample))
        {
            failed.Note("主通道 HTTP 404");
            failed.Finish(false);
        }
        using (var other = covers.Begin("https://i0.hdslb.com/bfs/archive/other.jpg")) other.Finish(true);
        imgFailChecks[4] = imgFailChecks[4] with { Status = DiagnosticStatus.Pass, Summary = "样图正常", Suggestion = null };
        var actual = covers.Snapshot();
        imgFailChecks.Add(actual);
        check(actual.Status == DiagnosticStatus.Fail && actual.Detail!.Contains("HTTP 404") &&
            !actual.Detail.Contains("private") && !actual.Detail.Contains("secret") && !actual.Detail.Contains("过期请求") &&
            NetworkDiagnosticService.BuildConclusion(imgFailChecks, null).Title == "视频封面加载失败",
            "failed real cover changes overall result even when probe and another cover pass, without sharing the URL");
        using (var retry = covers.Begin(sample + "2")) retry.Finish(true);
        check(covers.Snapshot().Status == DiagnosticStatus.Warn && covers.Snapshot().Detail!.Contains("重试成功"),
            "successful retry replaces unresolved failure despite changed query string");
    }

    private static void TestWin10IconFontFallbackGuard(Action<bool, string> check)
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var winUiDir = Path.Combine(repoRoot, "BiliTouch.WinUI");
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(winUiDir, "*.*", SearchOption.AllDirectories))
        {
            if (!(file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                continue;

            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.Contains("Segoe Fluent Icons", StringComparison.OrdinalIgnoreCase) &&
                    !line.Contains("Segoe MDL2 Assets", StringComparison.OrdinalIgnoreCase))
                {
                    offenders.Add($"{Path.GetRelativePath(repoRoot, file)}:{i + 1}");
                }
            }
        }
        check(offenders.Count == 0,
            offenders.Count == 0
                ? "Zero bare 'Segoe Fluent Icons' without 'Segoe MDL2 Assets' fallback across BiliTouch.WinUI"
                : $"Found bare 'Segoe Fluent Icons' without MDL2 fallback: {string.Join(", ", offenders)}");
    }

    private static void TestLegacyTouchpadWheelPhysics(Action<bool, string> check)
    {
        // 1. 老式高精度触控板（Synaptics/ELAN）连发 15 个 delta=-20（总 -300）：
        //    严格线性换算为 300 * 0.45 = 135 DIP，绝不被 WinUI 放大成 15 整格！
        var st1 = new WheelScrollPhysics.StreamState();
        double total100 = 0;
        for (var i = 0; i < 15; i++)
        {
            var r = WheelScrollPhysics.ComputeStep(st1, -20, 1000 + i * 10, sensitivityPercent: 100, systemWheelScrollLines: 3, viewportHeight: 800);
            total100 += r.PixelDelta;
            check(r.IsContinuous, $"Small delta packet #{i} classified as continuous");
        }
        check(Math.Abs(total100 - 135.0) < 0.01, $"15x(-20) micro-delta sums linearly to 135 DIP (actual={total100:F2})");

        // 2. 设置页灵敏度滑块 50% / 25% 精确等比缩放
        var st50 = new WheelScrollPhysics.StreamState();
        double total50 = 0;
        for (var i = 0; i < 15; i++)
            total50 += WheelScrollPhysics.ComputeStep(st50, -20, 1000 + i * 10, sensitivityPercent: 50, systemWheelScrollLines: 3, viewportHeight: 800).PixelDelta;
        check(Math.Abs(total50 - 67.5) < 0.01, $"50% sensitivity halves micro-delta travel to 67.5 DIP (actual={total50:F2})");

        // 3. 老式驱动兼容模式高频连发 ±120（每 16ms 一个 -120，连发 10 包）：平滑阻尼不飞屏
        var stBurst = new WheelScrollPhysics.StreamState();
        double burstTotal = 0;
        for (var i = 0; i < 10; i++)
            burstTotal += WheelScrollPhysics.ComputeStep(stBurst, -120, 2000 + i * 16, sensitivityPercent: 100, systemWheelScrollLines: 3, viewportHeight: 800).PixelDelta;
        check(burstTotal > 350 && burstTotal < 520, $"Rapid legacy 10x(-120) burst damped smoothly (actual={burstTotal:F1})");

        // 3b. 消除“布朗运动”：不同滑速（90ms -> 60ms -> 45ms -> 30ms -> 16ms）对应稳态滚动速度严格单调递增，无 42ms 断崖
        double MeasureSteadySpeed(int intervalMs)
        {
            var st = new WheelScrollPhysics.StreamState();
            double lastDelta = 0;
            for (var i = 0; i < 12; i++)
                lastDelta = WheelScrollPhysics.ComputeStep(st, -120, 10000 + i * intervalMs, 100, 3, 800).PixelDelta;
            return lastDelta * (1000.0 / intervalMs);
        }
        var v90 = MeasureSteadySpeed(90);
        var v60 = MeasureSteadySpeed(60);
        var v45 = MeasureSteadySpeed(45);
        var v30 = MeasureSteadySpeed(30);
        var v16 = MeasureSteadySpeed(16);
        check(v90 < v60 && v60 < v45 && v45 < v30 && v30 < v16,
            $"Legacy ±120 scroll speed strictly monotonic across swipe rates ({v90:F0} < {v60:F0} < {v45:F0} < {v30:F0} < {v16:F0} DIP/s)");

        // 4. 常规离散鼠标滚轮（150ms 间隔 -120）：单格保持清脆 78 DIP（3 行 × 26）且 IsContinuous=false
        var stMouse = new WheelScrollPhysics.StreamState();
        var m1 = WheelScrollPhysics.ComputeStep(stMouse, -120, 5000, sensitivityPercent: 100, systemWheelScrollLines: 3, viewportHeight: 800);
        var m2 = WheelScrollPhysics.ComputeStep(stMouse, -120, 5150, sensitivityPercent: 100, systemWheelScrollLines: 3, viewportHeight: 800);
        check(!m1.IsContinuous && !m2.IsContinuous && Math.Abs(m1.PixelDelta - 78.0) < 0.01 && Math.Abs(m2.PixelDelta - 78.0) < 0.01,
            $"Discrete mouse wheel stays crisp 78 DIP/notch (m1={m1.PixelDelta:F1}, m2={m2.PixelDelta:F1})");

        // 5. 反向立即标记 DirectionReversed
        var rev = WheelScrollPhysics.ComputeStep(stMouse, +120, 5200, sensitivityPercent: 100, systemWheelScrollLines: 3, viewportHeight: 800);
        check(rev.DirectionReversed && rev.PixelDelta < 0, "Wheel direction reversal detected immediately");

        // 6. 指数逼近收敛与 < 0.5px 吸附
        var mid = WheelScrollPhysics.AdvanceOffset(0, 100, 0.016, isContinuous: true);
        check(mid > 20 && mid < 40, $"Single 60Hz continuous frame advances smoothly ({mid:F1})");
        check(WheelScrollPhysics.AdvanceOffset(99.6, 100.0, 0.016, isContinuous: true) == 100.0,
            "Sub-0.5px residual snaps cleanly to target");
    }

    private static void TestWinUiTrayAndCloseContracts(Action<bool, string> check)
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var winButtonsSrc = File.ReadAllText(Path.Combine(repoRoot, "BiliTouch.WinUI", "Controls", "WindowButtonsControl.xaml.cs"));
        var mainWinSrc = File.ReadAllText(Path.Combine(repoRoot, "BiliTouch.WinUI", "MainWindow.xaml.cs"));
        var traySrc = File.ReadAllText(Path.Combine(repoRoot, "BiliTouch.WinUI", "Services", "WinUiTrayService.cs"));
        var imgCacheSrc = File.ReadAllText(Path.Combine(repoRoot, "BiliTouch.WinUI", "Services", "WinUiImageCache.cs"));

        check(winButtonsSrc.Contains("PostMessage(hwnd, WmClose", StringComparison.Ordinal),
            "WindowButtonsControl sends WM_CLOSE instead of bypassing AppWindow.Closing");
        check(mainWinSrc.Contains("WindowButtons.CloseOverride = TryMinimizeToTrayOnClose;", StringComparison.Ordinal),
            "MainWindow binds WindowButtons.CloseOverride to TryMinimizeToTrayOnClose");
        check(traySrc.Contains("public IntPtr hBalloonIcon;", StringComparison.Ordinal)
              && traySrc.Contains("RegisterWindowMessage(\"TaskbarCreated\")", StringComparison.Ordinal)
              && traySrc.Contains("msg == WmClose", StringComparison.Ordinal),
            "WinUiTrayService uses full V4 NOTIFYICONDATAW, TaskbarCreated recovery, and WM_CLOSE interception");
        check(imgCacheSrc.Contains("BitmapDecoder.GetDecoderInformationEnumerator()", StringComparison.Ordinal)
              && imgCacheSrc.Contains("bmp.ImageFailed +=", StringComparison.Ordinal)
              && imgCacheSrc.Contains("BiliImageUrlHelper.NormalizeImageUrl", StringComparison.Ordinal),
            "WinUiImageCache performs WIC WebP detection, BFS compatible transcoding, and ImageFailed fallback");
        var usesLogicalDecode = false;
        foreach (var rawLine in imgCacheSrc.Split('\n'))
        {
            var trimmed = rawLine.TrimStart();
            if (trimmed.StartsWith("//", StringComparison.Ordinal)) continue;
            if (trimmed.Contains("DecodePixelType.Logical", StringComparison.Ordinal))
            {
                usesLogicalDecode = true;
                break;
            }
        }
        check(!usesLogicalDecode,
            "WinUiImageCache never uses DecodePixelType.Logical (prevents Win10 unpackaged WinUI 3 decode failure)");
        check(imgCacheSrc.Contains("ShouldDefaultDisableWebpForOsBuild", StringComparison.Ordinal)
              && imgCacheSrc.Contains("MinimalValidLossyWebpBytes", StringComparison.Ordinal)
              && imgCacheSrc.Contains("SetSourceAsync", StringComparison.Ordinal)
              && imgCacheSrc.Contains("WriteableBitmap", StringComparison.Ordinal)
              && imgCacheSrc.Contains("ColorManagementMode.DoNotColorManage", StringComparison.Ordinal)
              && imgCacheSrc.Contains("UseProxy = false", StringComparison.Ordinal)
              && imgCacheSrc.Contains("GetDiagnosticSummary", StringComparison.Ordinal),
            "WinUiImageCache includes Win10 WebP policy, dual VP8/VP8L probe, stream+WriteableBitmap fallbacks, no-proxy fallback, and diagnostics");
    }
}
