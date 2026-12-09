using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading.Tasks;
using System.Xml.Linq;
using BiliTouch.Helpers;
using BiliTouch.Playback;
using BiliTouch.Services;

/// <summary>
/// v0.4.5 用户反馈 7 项核心修复回归测试（--v045-fixes，并纳入 --ci）：
/// 覆盖直播弹幕大表情/收藏集贴纸与内联表情调度、富文本蓝链与 @提及/BV/av/cv/ep/ss/URL/时间锚点切分、
/// 网络异常与 B 站业务码细分归因、以及内置网络环境诊断结论引擎。
/// </summary>
internal static class V045FeedbackFixesTests
{
    public static void Run(Action<bool, string> check)
    {
        TestDanmakuStickerAndInlineEmotes(check);
        TestRichTextTokenParser(check);
        TestApiErrorFormatter(check);
        TestNetworkDiagnosticConclusion(check);
        TestHotfixSemVerOrdering(check);
        TestPlaybackStateResolverAndBufferingUi(check);
        TestHappyEyeballsAndVirtualAdapterDetection(check);
        TestWinUiScrollViewerDirectChildMaxWidthGuard(check);
        TestDynamicArticleCardVisibility(check);
    }

    private static void TestDynamicArticleCardVisibility(Action<bool, string> check)
    {
        // 1. 现代普通 Opus 图文动态（DYNAMIC_TYPE_DRAW + major.opus 带 /opus/{id}，无 cv 号）：绝不能显示空白专栏卡
        using var opusDrawDoc = System.Text.Json.JsonDocument.Parse("""
        {
          "id_str": "1140000000000000001",
          "type": "DYNAMIC_TYPE_DRAW",
          "basic": { "comment_type": 11, "comment_id_str": "300001" },
          "modules": {
            "module_author": { "mid": 1001, "name": "UPTuber", "pub_time": "53分钟前" },
            "module_dynamic": {
              "major": {
                "type": "MAJOR_TYPE_OPUS",
                "opus": {
                  "jump_url": "//www.bilibili.com/opus/1140000000000000001",
                  "title": "",
                  "summary": { "text": "怎么还小号刷到我自己了" },
                  "pics": [{ "url": "https://i0.hdslb.com/bfs/new_dyn/demo.jpg", "width": 800, "height": 1200 }]
                }
              }
            }
          }
        }
        """);
        var opusDraw = DynamicParser.Parse(opusDrawDoc.RootElement);
        check(opusDraw != null && opusDraw.Kind == BiliTouch.Models.DynamicKind.ImageText
              && opusDraw.OpusId == "1140000000000000001" && !opusDraw.ShouldShowArticleCard,
            "Modern MAJOR_TYPE_OPUS image dynamic with OpusId does NOT show blank article card");

        // 2. B 站把部分普通图文标成 DYNAMIC_TYPE_ARTICLE + MAJOR_TYPE_OPUS + comment_type=11（无 cv）：纠偏为 ImageText 且不显示专栏卡
        using var mislabeledDoc = System.Text.Json.JsonDocument.Parse("""
        {
          "id_str": "1140000000000000002",
          "type": "DYNAMIC_TYPE_ARTICLE",
          "basic": { "comment_type": 11, "comment_id_str": "300002" },
          "modules": {
            "module_author": { "mid": 1002, "name": "TestUp", "pub_time": "10分钟前" },
            "module_dynamic": {
              "major": {
                "type": "MAJOR_TYPE_OPUS",
                "opus": {
                  "jump_url": "//www.bilibili.com/opus/1140000000000000002",
                  "summary": { "text": "日常配图" },
                  "pics": [{ "url": "https://i0.hdslb.com/bfs/new_dyn/demo2.jpg", "width": 800, "height": 600 }]
                }
              }
            }
          }
        }
        """);
        var mislabeled = DynamicParser.Parse(mislabeledDoc.RootElement);
        check(mislabeled != null && mislabeled.Kind == BiliTouch.Models.DynamicKind.ImageText && !mislabeled.ShouldShowArticleCard,
            "Mislabeled DYNAMIC_TYPE_ARTICLE Opus image dynamic normalized to ImageText without article card");

        // 3. 真正的专栏文章（major.article + cv 号）：正常展示专栏卡
        using var realArticleDoc = System.Text.Json.JsonDocument.Parse("""
        {
          "id_str": "1140000000000000003",
          "type": "DYNAMIC_TYPE_ARTICLE",
          "basic": { "comment_type": 12, "comment_id_str": "987654" },
          "modules": {
            "module_author": { "mid": 1003, "name": "Author", "pub_action": "投稿了文章" },
            "module_dynamic": {
              "major": {
                "type": "MAJOR_TYPE_ARTICLE",
                "article": { "id": 987654, "title": "深度长文标题", "desc": "摘要", "covers": ["https://i0.hdslb.com/bfs/article/c.jpg"] }
              }
            }
          }
        }
        """);
        var realArticle = DynamicParser.Parse(realArticleDoc.RootElement);
        check(realArticle != null && realArticle.Kind == BiliTouch.Models.DynamicKind.Article
              && realArticle.ArticleId == "987654" && realArticle.ShouldShowArticleCard,
            "Genuine MAJOR_TYPE_ARTICLE dynamic shows article card");

        // 4. 真正的 Opus 专栏（comment_type=12 / /read/cv...）：正常展示专栏卡
        using var opusArticleDoc = System.Text.Json.JsonDocument.Parse("""
        {
          "id_str": "1140000000000000004",
          "type": "DYNAMIC_TYPE_ARTICLE",
          "basic": { "comment_type": 12, "comment_id_str": "888888" },
          "modules": {
            "module_author": { "mid": 1004, "name": "Author2", "pub_action": "投稿了专栏" },
            "module_dynamic": {
              "major": {
                "type": "MAJOR_TYPE_OPUS",
                "opus": {
                  "jump_url": "//www.bilibili.com/opus/1140000000000000004",
                  "title": "Opus 专栏文章",
                  "summary": { "text": "专栏正文摘要" },
                  "pics": [{ "url": "https://i0.hdslb.com/bfs/article/o.jpg", "width": 1200, "height": 675 }]
                }
              }
            }
          }
        }
        """);
        var opusArticle = DynamicParser.Parse(opusArticleDoc.RootElement);
        check(opusArticle != null && opusArticle.Kind == BiliTouch.Models.DynamicKind.Article && opusArticle.ShouldShowArticleCard,
            "Genuine Opus article (comment_type=12) shows article card");
    }

    private static void TestWinUiScrollViewerDirectChildMaxWidthGuard(Action<bool, string> check)
    {
        // 向上查找 BiliTouch.WinUI 目录，静态守卫所有 XAML：
        // 禁止 <ScrollViewer> 的直接子元素直接设置 MaxWidth（WinUI 3 ScrollContentPresenter 会按 DesiredWidth 计算居中偏移导致短内容右移裁切）
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? winUiRoot = null;
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "BiliTouch.WinUI");
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "BiliTouch.WinUI.csproj")))
            {
                winUiRoot = candidate;
                break;
            }
            dir = dir.Parent;
        }
        check(winUiRoot != null, $"Located BiliTouch.WinUI source dir for XAML layout guard ({winUiRoot ?? "null"})");
        if (winUiRoot == null) return;

        var violations = new List<string>();
        foreach (var file in Directory.EnumerateFiles(winUiRoot, "*.xaml", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                continue;

            var doc = XDocument.Load(file, LoadOptions.SetLineInfo);
            foreach (var sv in doc.Descendants().Where(e => e.Name.LocalName == "ScrollViewer"))
            {
                foreach (var child in sv.Elements())
                {
                    if (child.Name.LocalName.StartsWith("ScrollViewer.", StringComparison.Ordinal))
                        continue;
                    if (child.Attribute("MaxWidth") != null)
                    {
                        var rel = Path.GetRelativePath(winUiRoot, file);
                        var line = (child as System.Xml.IXmlLineInfo)?.LineNumber ?? 0;
                        violations.Add($"{rel}:{line} <{child.Name.LocalName} MaxWidth=…>");
                    }
                }
            }
        }
        check(violations.Count == 0,
            violations.Count == 0
                ? "Zero WinUI ScrollViewer direct children set MaxWidth (immune to right-shift clipping)"
                : "ScrollViewer direct child MaxWidth violations: " + string.Join(", ", violations));
    }

    private static void TestHappyEyeballsAndVirtualAdapterDetection(Action<bool, string> check)
    {
        var v6a = IPAddress.Parse("2409:8c28:202:8::202");
        var v6b = IPAddress.Parse("2409:8c28:202:8::203");
        var v6c = IPAddress.Parse("2409:8c28:202:8::199");
        var v4a = IPAddress.Parse("112.13.99.1");
        var v4b = IPAddress.Parse("112.13.99.2");
        var v4c = IPAddress.Parse("112.13.99.3");
        var dual = new[] { v6a, v6b, v6c, v4a, v4b, v4c, v4a };

        // 1. 默认模式（Happy Eyeballs）：保留首地址族并严格交错 IPv6 / IPv4，确保第二候选就是 IPv4
        var he = NetworkSocketHelper.OrderCandidates(dual, preferIpv4: false, maxCandidates: 6);
        check(he.Count == 6
              && he[0].Equals(v6a) && he[1].Equals(v4a)
              && he[2].Equals(v6b) && he[3].Equals(v4b)
              && he[4].Equals(v6c) && he[5].Equals(v4c),
            "Happy Eyeballs interleaves IPv6 and IPv4 candidates starting from primary family");

        // 2. 优先 IPv4 模式：全部 IPv4 置前，末尾仅保留 IPv6 兜底
        var pref4 = NetworkSocketHelper.OrderCandidates(dual, preferIpv4: true, maxCandidates: 4);
        check(pref4.Count == 4
              && pref4[0].Equals(v4a) && pref4[1].Equals(v4b)
              && pref4[2].Equals(v4c) && pref4[3].Equals(v6a),
            "PreferIpv4 orders all IPv4 addresses ahead of IPv6 fallback");

        // 3. 纯 IPv6 域名在 PreferIpv4=true 下依然保留 IPv6，不会返回空列表
        var v6Only = NetworkSocketHelper.OrderCandidates(new[] { v6a, v6b }, preferIpv4: true);
        check(v6Only.Count == 2 && v6Only[0].Equals(v6a),
            "PreferIpv4 retains IPv6 addresses when host has no A record");

        // 4. 实机环回 TCP 建连与并发释放测试
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var acceptTask = listener.AcceptTcpClientAsync();
        using var stream = NetworkSocketHelper.ConnectWithHappyEyeballsAsync(
            "localhost", port, () => true, System.Threading.CancellationToken.None, staggerDelayMs: 80)
            .AsTask().GetAwaiter().GetResult();
        using var server = acceptTask.GetAwaiter().GetResult();
        check(stream.CanRead && stream.CanWrite && server.Connected,
            "NetworkSocketHelper connects cleanly over IPv4 loopback");

        // 5. 虚拟 TUN 代理网卡识别（排除普通 Wi-Fi / 以太网）
        var detected = NetworkDiagnosticService.DetectVirtualTunnelAdapters(new[]
        {
            ("WLAN", "Marvell AVASTAR Wireless-AC Network Controller"),
            ("Ethernet", "Intel(R) Ethernet Connection"),
            ("Meta", "Mihomo Wintun Userspace Tunnel"),
            ("Clash", "Clash Meta TUN Adapter")
        });
        check(detected.Count == 2 && detected.Contains("Meta") && detected.Contains("Clash"),
            $"DetectVirtualTunnelAdapters identifies TUN adapters without false positives (count={detected.Count})");
    }

    private static void TestPlaybackStateResolverAndBufferingUi(Action<bool, string> check)
    {
        // 1. 慢网起播时首帧门控超时但流尚未 FILE_LOADED，必须保持 Opening 而非退回 Idle
        check(PlaybackStateResolver.Compute(
                eofReached: false, fileLoaded: false, isLooping: false,
                awaitingFirstFramePauseGate: false, userRequestedPause: false,
                isOpening: true, isPaused: false, isBuffering: false, isSeeking: false, isIdle: true)
            == PlaybackState.Opening,
            "Slow startup after first-frame gate stays Opening instead of Idle");

        // 2. 已加载流在播放中途因网络波动/HTTP重连/DASH断流进入 core-idle=yes（即便 paused-for-cache=no），必须归类为 Buffering
        check(PlaybackStateResolver.Compute(
                eofReached: false, fileLoaded: true, isLooping: false,
                awaitingFirstFramePauseGate: false, userRequestedPause: false,
                isOpening: false, isPaused: false, isBuffering: false, isSeeking: false, isIdle: true)
            == PlaybackState.Buffering,
            "Loaded stream entering core-idle while unpaused maps to Buffering");

        // 3. 慢网 seek 期间 seeking=yes 且 paused-for-cache=no，必须归类为 Buffering
        check(PlaybackStateResolver.Compute(
                eofReached: false, fileLoaded: true, isLooping: false,
                awaitingFirstFramePauseGate: false, userRequestedPause: false,
                isOpening: false, isPaused: false, isBuffering: false, isSeeking: true, isIdle: false)
            == PlaybackState.Buffering,
            "Unpaused seek maps to Buffering");

        // 4. 用户在缓冲期间主动点击暂停，必须立刻进入 Paused（隐藏转圈并切回播放三角）
        check(PlaybackStateResolver.Compute(
                eofReached: false, fileLoaded: true, isLooping: false,
                awaitingFirstFramePauseGate: false, userRequestedPause: true,
                isOpening: false, isPaused: true, isBuffering: true, isSeeking: false, isIdle: true)
            == PlaybackState.Paused,
            "Explicit user pause overrides paused-for-cache and maps to Paused");

        // 5. Stop 后未加载且未打开流 -> Idle
        check(PlaybackStateResolver.Compute(
                eofReached: false, fileLoaded: false, isLooping: false,
                awaitingFirstFramePauseGate: false, userRequestedPause: false,
                isOpening: false, isPaused: false, isBuffering: false, isSeeking: false, isIdle: true)
            == PlaybackState.Idle,
            "Stopped engine maps cleanly to Idle");

        // 6. 左下角播放/暂停图标语义：未主动暂停时 Opening / Buffering 必须保持暂停双竖线，绝不误变播放三角
        check(PlaybackStateResolver.ShouldShowPauseIcon(PlaybackState.Playing, isPausedByUser: false),
            "Playing shows Pause icon");
        check(PlaybackStateResolver.ShouldShowPauseIcon(PlaybackState.Buffering, isPausedByUser: false),
            "Buffering without user pause keeps Pause icon (no misleading Play triangle)");
        check(PlaybackStateResolver.ShouldShowPauseIcon(PlaybackState.Opening, isPausedByUser: false),
            "Opening without user pause keeps Pause icon");
        check(!PlaybackStateResolver.ShouldShowPauseIcon(PlaybackState.Paused, isPausedByUser: true),
            "User-paused shows Play triangle");
        check(!PlaybackStateResolver.ShouldShowPauseIcon(PlaybackState.Buffering, isPausedByUser: true),
            "Buffering while user paused shows Play triangle");
        check(!PlaybackStateResolver.ShouldShowPauseIcon(PlaybackState.Ended, isPausedByUser: false),
            "Ended shows Play triangle");

        // 7. 缓冲文案与网速格式化
        check(PlaybackStateResolver.FormatCacheSpeed(512) == "512 B/s", "FormatCacheSpeed bytes");
        check(PlaybackStateResolver.FormatCacheSpeed(256 * 1024) == "256 KB/s", "FormatCacheSpeed KB/s");
        check(PlaybackStateResolver.FormatCacheSpeed(2L * 1024 * 1024 + 512 * 1024) == "2.5 MB/s", "FormatCacheSpeed MB/s");

        var (p1, s1) = PlaybackStateResolver.FormatBufferingLabels(PlaybackState.Buffering, 42, 300 * 1024, isSeeking: false);
        check(p1 == "正在缓冲 42%" && s1 == "当前网速 300 KB/s", $"FormatBufferingLabels pct+speed ({p1} | {s1})");

        var (p2, s2) = PlaybackStateResolver.FormatBufferingLabels(PlaybackState.Buffering, 0, 0, isSeeking: false);
        check(p2 == "正在缓冲…" && s2.Contains("等待视频数据", StringComparison.Ordinal),
            $"FormatBufferingLabels fallback ({p2} | {s2})");

        var (p3, _) = PlaybackStateResolver.FormatBufferingLabels(PlaybackState.Buffering, 0, 0, isSeeking: true);
        check(p3 == "正在定位并缓冲…", $"FormatBufferingLabels seeking ({p3})");
    }

    private static void TestHotfixSemVerOrdering(Action<bool, string> check)
    {
        check(CoreUpdateService.CompareVersionStrings("v0.4.5-fix1", "0.4.5") > 0,
            "Hotfix v0.4.5-fix1 ranks newer than base 0.4.5");
        check(CoreUpdateService.CompareVersionStrings("v0.4.5-fix2", "v0.4.5-fix1") > 0,
            "Hotfix v0.4.5-fix2 ranks newer than v0.4.5-fix1");
        check(CoreUpdateService.CompareVersionStrings("v0.4.5-fix1", "v0.4.5-rc1") > 0,
            "Hotfix v0.4.5-fix1 ranks newer than prerelease v0.4.5-rc1");
        check(CoreUpdateService.CompareVersionStrings("v0.4.5", "v0.4.5-beta1") > 0,
            "Stable v0.4.5 still ranks newer than v0.4.5-beta1");
        check(CoreUpdateService.CompareVersionStrings("v0.4.6", "v0.4.5-fix1") > 0,
            "Next minor v0.4.6 ranks newer than v0.4.5-fix1");
    }

    private static void TestDanmakuStickerAndInlineEmotes(Action<bool, string> check)
    {
        var engine = new DanmakuEngine { Enabled = true, BaseFontSize = 20f, AreaFraction = 0.8f };
        var sticker = new DanmakuEmoteInfo("https://i0.hdslb.com/bfs/garb/sticker.png", 160, 160, IsSticker: true);

        // 纯贴纸弹幕（Text 为空）也能通过过滤并正确分配轨道和尺寸
        engine.EmitImmediate("", 0xFFFFFF, mode: 1, viewportWidth: 1280f, viewportHeight: 720f, isSelf: false, sticker: sticker, inlineEmotes: null);
        var items = engine.Step(0, 0.016, 1280f, 720f, isPlaying: true);
        check(items.Count == 1 && items[0].Sticker?.Url == sticker.Url,
            $"Pure sticker danmaku spawns with empty text (count={items.Count})");
        check(items.Count == 1 && items[0].MeasuredWidth >= 32f,
            $"Sticker danmaku computes valid width (w={items[0].MeasuredWidth:F1})");

        // 内联表情混排切分：只识别字典内的已知表情，保留普通文本与未知方括号文本
        var emotes = new Dictionary<string, DanmakuEmoteInfo>(StringComparer.Ordinal)
        {
            ["[花]"] = new DanmakuEmoteInfo("https://i0.hdslb.com/bfs/live/flower.png"),
            ["[dog]"] = new DanmakuEmoteInfo("https://i0.hdslb.com/bfs/live/dog.png")
        };
        var segs = DanmakuEngine.SplitEmoteSegments("太强了[花]哈哈[未知][dog]!", emotes);
        check(segs.Count == 5
              && !segs[0].IsEmote && segs[0].Text == "太强了"
              && segs[1].IsEmote && segs[1].Token == "[花]"
              && !segs[2].IsEmote && segs[2].Text == "哈哈[未知]"
              && segs[3].IsEmote && segs[3].Token == "[dog]"
              && !segs[4].IsEmote && segs[4].Text == "!",
            $"SplitEmoteSegments accurately splits text and inline emotes (count={segs.Count})");

        var (sw, sh) = DanmakuEngine.ComputeStickerDisplaySize(new DanmakuEmoteInfo("https://x/y.png", 1000, 10, true), 20f);
        check(sh >= 28f && sw <= 20f * 6.5f + 1f && sw >= sh,
            $"ComputeStickerDisplaySize clamps extreme aspect ratio safely ({sw:F0}x{sh:F0})");
    }

    private static void TestRichTextTokenParser(Action<bool, string> check)
    {
        var sample = "看看 @中三 的视频 BV1xx411c7mD 和 av170001、cv12345、ep88、ss99，短链 b23.tv/abcXYZ，网页 https://en.wikipedia.org/wiki/C_(programming_language)。邮箱 foo@bar.com 不算，空降 01:23 见！";
        var tokens = RichTextTokenParser.Tokenize(sample, enableLinks: true, enableMentions: true, enableTimestamps: true);

        bool Has(RichTextTokenKind kind, string target)
        {
            foreach (var t in tokens)
                if (t.Kind == kind && string.Equals(t.Target, target, StringComparison.Ordinal)) return true;
            return false;
        }

        check(Has(RichTextTokenKind.Mention, "中三"), "RichTextTokenParser extracts @mention");
        check(Has(RichTextTokenKind.BiliId, "BV1xx411c7mD"), "RichTextTokenParser extracts bare BV id");
        check(Has(RichTextTokenKind.BiliId, "av170001"), "RichTextTokenParser extracts bare av id");
        check(Has(RichTextTokenKind.BiliId, "cv12345"), "RichTextTokenParser extracts bare cv id");
        check(Has(RichTextTokenKind.BiliId, "ep88"), "RichTextTokenParser extracts bare ep id");
        check(Has(RichTextTokenKind.BiliId, "ss99"), "RichTextTokenParser extracts bare ss id");
        check(Has(RichTextTokenKind.Url, "https://b23.tv/abcXYZ"), "RichTextTokenParser normalizes bare b23.tv short URL");
        check(Has(RichTextTokenKind.Url, "https://en.wikipedia.org/wiki/C_(programming_language)"),
            "RichTextTokenParser keeps balanced parentheses in URL and trims trailing punctuation");
        check(!Has(RichTextTokenKind.Mention, "bar"), "RichTextTokenParser ignores email addresses as mentions");
        check(Has(RichTextTokenKind.Timestamp, "83"), "RichTextTokenParser parses timestamp 01:23 -> 83s");

        // URL 内部端口与冒号不能被误拆为时间锚点
        var urlOnly = RichTextTokenParser.Tokenize("见 https://example.com:8080/12:34 详情", enableLinks: true, enableMentions: true, enableTimestamps: true);
        var hasTsInUrl = false;
        foreach (var t in urlOnly)
            if (t.Kind == RichTextTokenKind.Timestamp) hasTsInUrl = true;
        check(!hasTsInUrl, "RichTextTokenParser does not split timestamps inside URLs");
    }

    private static void TestApiErrorFormatter(Action<bool, string> check)
    {
        var dnsMsg = ApiErrorFormatter.DescribeException(new HttpRequestException("dns", new SocketException((int)SocketError.HostNotFound)), proxyOverride: "");
        check(dnsMsg.Contains("DNS 解析失败", StringComparison.Ordinal), $"Socket HostNotFound classified as DNS failure ({dnsMsg})");

        var proxyRefused = ApiErrorFormatter.DescribeException(new HttpRequestException("refused", new SocketException((int)SocketError.ConnectionRefused)), proxyOverride: "http://127.0.0.1:7890");
        check(proxyRefused.Contains("系统代理拒绝", StringComparison.Ordinal) && proxyRefused.Contains("127.0.0.1:7890", StringComparison.Ordinal),
            $"ConnectionRefused with proxy reports proxy address ({proxyRefused})");

        var tlsMsg = ApiErrorFormatter.DescribeException(new HttpRequestException("ssl", new AuthenticationException("cert")), proxyOverride: "");
        check(tlsMsg.Contains("TLS", StringComparison.Ordinal), $"AuthenticationException classified as TLS error ({tlsMsg})");

        var timeoutProxy = ApiErrorFormatter.DescribeException(new TaskCanceledException("timeout"), proxyOverride: "http://127.0.0.1:7890");
        check(timeoutProxy.Contains("超时", StringComparison.Ordinal) && timeoutProxy.Contains("127.0.0.1:7890", StringComparison.Ordinal),
            $"Timeout with proxy surfaces active proxy ({timeoutProxy})");

        check(ApiErrorFormatter.DescribeBiliCode(-404).Contains("不存在", StringComparison.Ordinal), "Bili code -404 mapped");
        check(ApiErrorFormatter.DescribeBiliCode(-352).Contains("风控", StringComparison.Ordinal), "Bili code -352 mapped");
        check(ApiErrorFormatter.DescribeBiliCode(-412).Contains("限流", StringComparison.Ordinal), "Bili code -412 mapped");
        check(ApiErrorFormatter.DescribeBiliCode(-10403).Contains("地区", StringComparison.Ordinal), "Bili code -10403 mapped");
        check(ApiErrorFormatter.DescribeBiliCode(62002).Contains("不可见", StringComparison.Ordinal), "Bili code 62002 mapped");
        check(ApiErrorFormatter.DescribeHttpNonJson(HttpStatusCode.PreconditionFailed).Contains("412", StringComparison.Ordinal), "HTTP 412 non-JSON mapped");
        check(ApiErrorFormatter.DescribeHttpNonJson(HttpStatusCode.OK, "<html>risk</html>").Contains("网页", StringComparison.Ordinal), "HTML 200 risk page detected");

        check(ApiErrorFormatter.IsTransientNetworkException(new TaskCanceledException()), "TaskCanceledException is retryable transient error");
        check(!ApiErrorFormatter.IsTransientNetworkException(new AuthenticationException()), "AuthenticationException is NOT transient");
    }

    private static void TestNetworkDiagnosticConclusion(Action<bool, string> check)
    {
        var proxyDeadChecks = new List<DiagnosticCheckItem>
        {
            new("net", "本机网络与系统代理", DiagnosticStatus.Fail, 12, "系统代理无法连接", Suggestion: "关闭残留系统代理"),
            new("dns", "DNS 域名解析", DiagnosticStatus.Pass, 8, "正常")
        };
        var c1 = NetworkDiagnosticService.BuildConclusion(proxyDeadChecks, "http://127.0.0.1:7890");
        check(c1.Title == "系统代理不可达" && c1.Suggestions.Count == 1,
            $"Diagnostic concludes dead proxy accurately ({c1.Title})");

        var targetFailChecks = new List<DiagnosticCheckItem>
        {
            new("net", "本机网络与系统代理", DiagnosticStatus.Pass, -1, "直连"),
            new("dns", "DNS 域名解析", DiagnosticStatus.Pass, 15, "正常"),
            new("api", "主站 API", DiagnosticStatus.Pass, 42, "正常"),
            new("cdn", "视频 CDN", DiagnosticStatus.Pass, 66, "正常"),
            new("target", "目标稿件探测", DiagnosticStatus.Fail, 50, "稿件不可见 (62002)")
        };
        var c2 = NetworkDiagnosticService.BuildConclusion(targetFailChecks, null, targetBvid: "BV1test123456");
        check(c2.Title == "网络正常 · 该稿件受限或异常",
            $"Diagnostic separates healthy network from restricted video ({c2.Title})");

        var recoveredChecks = new List<DiagnosticCheckItem>
        {
            new("net", "本机网络与系统代理", DiagnosticStatus.Pass, -1, "直连"),
            new("dns", "DNS 域名解析", DiagnosticStatus.Pass, 12, "正常"),
            new("api", "主站 API", DiagnosticStatus.Pass, 35, "正常"),
            new("cdn", "视频 CDN", DiagnosticStatus.Pass, 55, "正常"),
            new("target", "目标稿件探测", DiagnosticStatus.Pass, 48, "已恢复")
        };
        var c3 = NetworkDiagnosticService.BuildConclusion(recoveredChecks, null, targetBvid: "BV1test123456", lastError: "网络请求超时");
        check(c3.Title == "当前已恢复正常",
            $"Diagnostic identifies transient recovery when re-probe passes ({c3.Title})");

        var report = new NetworkDiagnosticReport(
            DateTimeOffset.Now, "BV1test123456", 0, "测试视频", "网络请求超时",
            recoveredChecks, c3.Title, c3.Conclusion, c3.Suggestions);
        var plain = report.ToPlainTextReport("0.4.5");
        check(plain.Contains("BV1test123456", StringComparison.Ordinal) && plain.Contains("当前已恢复正常", StringComparison.Ordinal),
            "ToPlainTextReport formats target bvid and overall conclusion");
    }
}
