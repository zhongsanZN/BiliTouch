using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiliTouch.Helpers;
using BiliTouch.Models;

namespace BiliTouch.Services;

public partial class ApiClient
{
    // ---------------------------------------------------------------- 直播

    /// <summary>
    /// 首页「直播」tab 依次尝试的父分区。
    ///
    /// 0 = 全部(按人气排全站), 先问它; 拿不到再退回娱乐(1) 与游戏(2) 这两个大户。
    /// 只多一两次请求, 比"某个分区被风控/临时为空就整页空白"稳得多。
    /// </summary>
    private static readonly int[] LiveParentAreas = { 0, 1, 2 };

    /// <summary>
    /// 取直播列表(按人气排序)。
    ///
    /// 用 `room/v1/Area/getRoomList`。**不要**换成 `xlive/web-interface/v1/second/getList` ——
    /// 后者现在必返回 `-352`(风控), 同参数用 curl 直打也是 -352, 加 buvid3、加
    /// Origin/Referer、加 web_location 都一样, 属于接口本身不再对第三方开放;
    /// 这个老接口反而一直可用(实测 page_size=20 稳定给满 20 条, 且 online 严格降序)。
    ///
    /// 它的 `data` 是**裸数组**(不是 second/getList 那种 { list: [...] }), 所以解析走两条路。
    /// </summary>
    public async Task<(bool ok, string? err, List<VideoItem>? items)> GetLiveListAsync(int page = 1)
    {
        try
        {
            await EnsureBuvidAsync();
            string? lastErr = null;

            foreach (var parentArea in LiveParentAreas)
            {
                var (code, msg, data) = await GetJsonAsync(
                    "https://api.live.bilibili.com/room/v1/Area/getRoomList",
                    new Dictionary<string, string>
                    {
                        ["platform"] = "web",
                        ["parent_area_id"] = parentArea.ToString(),
                        ["cate_id"] = "0",
                        ["area_id"] = "0",
                        ["sort_type"] = "online",
                        ["page"] = page.ToString(),
                        ["page_size"] = "20"
                    },
                    referer: "https://live.bilibili.com/");
                if (code != 0 || data == null)
                {
                    // 错误原文透出去(比吞掉有用): -352 是风控, -412 是被拦, 文字能说明情况
                    lastErr = msg ?? $"请求失败 (code {code})";
                    continue;
                }

                var items = new List<VideoItem>();
                foreach (var e in LiveItemsOf(data.Value))
                {
                    var roomId = GetLong(e, "roomid");
                    if (roomId <= 0) roomId = GetLong(e, "room_id");
                    if (roomId <= 0) continue;

                    // 封面字段各版本不一: cover / system_cover / user_cover / show_cover 都见过
                    var cover = GetStr(e, "cover");
                    if (cover.Length == 0) cover = GetStr(e, "system_cover");
                    if (cover.Length == 0) cover = GetStr(e, "user_cover");
                    if (cover.Length == 0) cover = GetStr(e, "show_cover");
                    if (cover.Length == 0) cover = GetStr(e, "keyframe");

                    var item = new VideoItem
                    {
                        RoomId = roomId,
                        Title = GetStr(e, "title").StripHtml(),
                        Author = GetStr(e, "uname"),
                        // 主播 mid(直播接口里叫 uid): 卡片下方点 UP 主名也能进他的主页
                        OwnerMid = GetLong(e, "uid"),
                        Cover = UrlUtil.Normalize(cover),
                        // 直播间没有时长, 这里放"直播中"当角标, 复用卡片上那个时长位
                        Duration = "直播中",
                        ViewCount = Math.Max(0, GetLong(e, "online"))
                    };
                    items.Add(item);
                }

                if (items.Count > 0) return (true, null, items);
                lastErr = "这个分区现在没有直播";
            }

            return (false, lastErr ?? "没有取到直播列表", null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    /// <summary>
    /// 直播列表的条目枚举。兼容两种响应形态:
    ///   - 裸数组           (room/v1/Area/getRoomList)
    ///   - { list: [...] }  (xlive/.../second/getList 那一族)
    /// </summary>
    private static IEnumerable<JsonElement> LiveItemsOf(JsonElement data)
    {
        if (data.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in data.EnumerateArray())
                if (e.ValueKind == JsonValueKind.Object) yield return e;
            yield break;
        }
        if (data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("list", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in arr.EnumerateArray())
                if (e.ValueKind == JsonValueKind.Object) yield return e;
        }
    }

    /// <summary>
    /// 取「我关注的主播」里正在直播的列表(动态页右栏"关注直播"看板的数据源, 2026-10-31 新增)。
    ///
    /// ★★★ 接口(2026-11-03 修): 直接用官方 PC 直播页左栏「关注」面板的接口
    ///   GET /xlive/web-ucenter/v1/xfetter/GetWebList?hit_ab=true
    ///     → data.rooms[]{room_id, uid, uname, face, title, live_status, …}
    ///
    ///   ★ 之前那套"两段式"(先 /x/relation/followings 再 POST
    ///     /room/v1/Room/get_status_info_by_uids)有两个致命问题:
    ///       ① 状态接口**只认 form 编码**, 发 application/json 会返回
    ///          code=1 "invalid params"; 旧代码偏偏只发 JSON, 于是看板永远是空的;
    ///       ② 只查关注列表的**第一页 30 个**, 关注数 >30 时后面的人开播永远看不到
    ///          (实测关注 200+ 人时, 正在播的人里有相当一部分排在第 30 名之后)。
    ///     现在一次请求就能拿到"全部关注里正在直播的", 与关注总数无关。
    ///
    ///   · hit_ab=true 时 data.rooms 是**全部**正在直播的(不是前 10 个);
    ///     代价是 online/live_time/cover_from_user 被置 0/空。看板只用
    ///     uname/face/title/room_id, 不受影响(头像用 face, 比房间封面更像"人")。
    ///   · live_status: 0=未开播, 1=直播中, 2=轮播。看板只收 **1**。
    /// </summary>
    public async Task<(bool ok, string? err, List<VideoItem>? items)> GetFollowingLiveAsync()
    {
        try
        {
            if (!SessionManager.Instance.HasLogin)
                return (false, "请先登录后查看关注直播", null);
            await EnsureBuvidAsync();

            var (code, msg, data) = await GetJsonAsync(
                "https://api.live.bilibili.com/xlive/web-ucenter/v1/xfetter/GetWebList",
                new Dictionary<string, string> { ["hit_ab"] = "true" },
                referer: "https://live.bilibili.com/");
            if (code != 0)
                return (false, code == -352 ? "B 站风控拦截(请稍后再试)" : (msg ?? $"查询关注直播失败 (code {code})"), null);
            // code=0 但没有 data: 当作"没人在播"处理成空列表, 不能报失败 ——
            // 失败分支会保留上一次的列表, 主播下播后看板会一直挂着旧条目。
            if (data == null) return (true, null, new List<VideoItem>());

            // rooms 与 list 内容相同(接口两个字段都给); rooms 缺失时退回 list
            if (!TryGetLiveArray(data.Value, out var rooms))
                return (true, null, new List<VideoItem>());

            var items = new List<VideoItem>();
            var seenRooms = new HashSet<long>();
            foreach (var e in rooms.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                // live_status: 0=未开播, 1=直播中, 2=轮播(轮播不算"正在直播")
                if (GetIntSafe(e, "live_status") != 1) continue;

                // room_id 是真实房间号; 老字段 roomid / short_id 只作兜底
                var roomId = GetLongSafe(e, "room_id");
                if (roomId <= 0) roomId = GetLongSafe(e, "roomid");
                if (roomId <= 0) roomId = GetLongSafe(e, "short_id");
                if (roomId <= 0 || !seenRooms.Add(roomId)) continue;

                // hit_ab=true 时 room_cover/cover_from_user/keyframe 都为空,
                // 但 face(主播头像)始终有值 —— 看板头像本来就更适合用 face。
                var cover = GetStr(e, "face");
                if (cover.Length == 0) cover = GetStr(e, "cover_from_user");
                if (cover.Length == 0) cover = GetStr(e, "keyframe");
                if (cover.Length == 0) cover = GetStr(e, "room_cover");

                var author = GetStr(e, "uname");
                if (author.Length == 0) author = GetStr(e, "nickname");

                items.Add(new VideoItem
                {
                    RoomId = roomId,
                    Title = GetStr(e, "title").StripHtml(),
                    Author = author,
                    OwnerMid = GetLongSafe(e, "uid"),
                    AuthorFace = UrlUtil.Normalize(GetStr(e, "face")),
                    Cover = UrlUtil.Normalize(cover),
                    Duration = "直播中",
                    ViewCount = Math.Max(0, GetLongSafe(e, "online"))
                });
            }
            // 按 人气 倒序: 看板是"谁在播"的快照, 热的排前面。
            // (hit_ab=true 时 online 恒为 0, 此时保持接口原顺序即可。)
            if (items.Exists(i => i.ViewCount > 0))
                items.Sort((a, b) => b.ViewCount.CompareTo(a.ViewCount));
            return (true, null, items);
        }
        catch (Exception ex)
        {
            CoreHost.ReportError(ex);
            return (false, ex.Message, null);
        }
    }

    /// <summary>从 GetWebList 的 data 里取直播房间数组(rooms 优先, list 兜底)。</summary>
    private static bool TryGetLiveArray(JsonElement data, out JsonElement rooms)
    {
        if (data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("rooms", out rooms) && rooms.ValueKind == JsonValueKind.Array)
            return true;
        if (data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("list", out rooms) && rooms.ValueKind == JsonValueKind.Array)
            return true;
        rooms = default;
        return false;
    }

    /// <summary>
    /// 取某个直播间的播放地址(单条可直接喂给 LibVLC 的 URL)。
    ///
    /// 接口: /xlive/web-room/v2/index/getRoomPlayInfo —— 返回的是一棵树:
    ///   data.playurl_info.playurl.stream[]  (按协议分: http_stream / http_hls)
    ///     └ format[]  (按封装分: flv / ts / fmp4)
    ///         └ codec[]  (AVC / HEVC)
    ///             └ url_info[]  → host + base_url 拼出完整地址
    /// 优先选 http_stream + flv: 延迟最低, LibVLC 也最稳; 拿不到再退回列表里第一个。
    /// </summary>
    public async Task<(bool ok, string? err, string? url)> GetLivePlayUrlAsync(long roomId, int qn = 0)
    {
        var r = await GetLivePlayUrlExAsync(roomId, qn);
        return (r.ok, r.err, r.url);
    }

    /// <summary>
    /// 直播弹幕服务器信息(2026-11-04)。
    ///
    /// ★★ 这个接口**必须走 WBI 签名**, 否则一律返回 `-352`(风控) ——
    ///   2026-11-04 实测: 裸请求、带 buvid cookie、带完整登录 cookie 全都是 -352;
    ///   补上 w_rid/wts 后立刻 code=0, 拿到 244 字节 token 和 6 个服务器。
    ///   同一份代码里 `getRoomPlayInfo` 却不需要签名(它一直正常), 所以这个坑很容易漏。
    ///
    /// 返回 wss 地址 + token + uid(未登录时接口给 0, 认证包里照传即可)。
    /// </summary>
    public async Task<(string? url, string token, long uid, string? err)>
        GetLiveDanmakuInfoAsync(long roomId)
    {
        try
        {
            if (roomId <= 0) return (null, "", 0, "缺少直播间号");
            await EnsureBuvidAsync();

            var (code, msg, data) = await GetJsonAsync(
                "https://api.live.bilibili.com/xlive/web-room/v1/index/getDanmuInfo",
                new Dictionary<string, string>
                {
                    ["id"] = roomId.ToString(),
                    ["type"] = "0",
                },
                sign: true,                     // ★ 关键: 必须签名, 见上面的说明
                referer: $"https://live.bilibili.com/{roomId}");

            if (code != 0 || data == null)
            {
                // Older public player configuration remains available on networks where the
                // newer signed endpoint is rejected. It returns the same WebSocket token/hosts.
                var legacy = await GetJsonAsync("https://api.live.bilibili.com/room/v1/Danmu/getConf",
                    new() { ["room_id"] = roomId.ToString(), ["platform"] = "pc", ["player"] = "web" },
                    allowRetry: false, referer: $"https://live.bilibili.com/{roomId}", riskRetries: 0);
                if (legacy.code != 0 || legacy.data == null)
                    return (null, "", 0, code == -352 ? "B站暂时拦截弹幕连接（-352），可登录或在网页版完成验证后重试" : msg ?? $"获取弹幕服务器失败 (code {code})");
                data = legacy.data;
            }

            var d = data.Value;
            var token = d.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString() ?? "" : "";
            var uid = 0L;
            if (d.TryGetProperty("uid", out var u))
            {
                if (u.ValueKind == JsonValueKind.Number) u.TryGetInt64(out uid);
                else if (u.ValueKind == JsonValueKind.String && long.TryParse(u.GetString(), out var p)) uid = p;
            }

            // host_list[0] 通常是最近的接入点; wss_port 是 TLS 端口
            if ((!d.TryGetProperty("host_list", out var hosts) && !d.TryGetProperty("host_server_list", out hosts)) || hosts.ValueKind != JsonValueKind.Array ||
                hosts.GetArrayLength() == 0)
                return (null, token, uid, "没有可用的弹幕服务器");

            var h0 = hosts[0];
            var host = h0.TryGetProperty("host", out var hv) ? hv.GetString() ?? "" : "";
            var port = 443;
            if (h0.TryGetProperty("wss_port", out var pv) && pv.ValueKind == JsonValueKind.Number)
                port = pv.GetInt32();
            if (host.Length == 0) return (null, token, uid, "弹幕服务器地址为空");

            return ($"wss://{host}:{port}/sub", token, uid, null);
        }
        catch (Exception ex)
        {
            return (null, "", 0, ex.Message);
        }
    }

    /// <summary>
    /// 直播取流(带清晰度)。返回**实际拿到的档位**与可选档位列表。
    ///
    /// ★ 2026-11-04 之前这里写死 `qn=0`(让服务端给默认档), 于是用户永远只能看默认清晰度,
    ///   控制栏上连"清晰度"按钮都不显示。但 B 站直播**支持选档**:
    ///   `playurl_info.playurl.g_qn_desc` 给出全部可选档位, `qn` 传对应值就能要那一档。
    /// ★ 能真拿到哪一档还取决于登录态与主播推流: 未登录通常封顶 720p, 登录后按账号权限给原画。
    /// </summary>
    public async Task<(bool ok, string? err, string? url, int actualQn, List<(int qn, string label)> options)>
        GetLivePlayUrlExAsync(long roomId, int qn = 0)
    {
        var r = await GetLivePlayUrlWithBackupsAsync(roomId, qn);
        return (r.ok, r.err, r.url, r.actualQn, r.options);
    }

    /// <summary>直播取流（带清晰度与多 CDN 备用线路），供直播间在主节点卡顿/403 时自动切换重试。</summary>
    public async Task<(bool ok, string? err, string? url, List<string> backups, int actualQn, List<(int qn, string label)> options)>
        GetLivePlayUrlWithBackupsAsync(long roomId, int qn = 0)
    {
        var r = await GetLivePlayLinesAsync(roomId, qn);
        if (!r.ok || r.lines.Count == 0)
            return (false, r.err, null, new List<string>(), r.actualQn, r.options);
        return (true, null, r.lines[0].Url, r.lines.Skip(1).Take(6).Select(l => l.Url).ToList(), r.actualQn, r.options);
    }

    /// <summary>直播取流（返回完整结构化可选线路列表：FLV 低延迟多 CDN + HEVC + HLS 分片抗弱网线路）。</summary>
    public async Task<(bool ok, string? err, List<LiveStreamLine> lines, int actualQn, List<(int qn, string label)> options)>
        GetLivePlayLinesAsync(long roomId, int qn = 0)
    {
        try
        {
            if (roomId <= 0) return (false, "缺少直播间号", new List<LiveStreamLine>(), 0, new());
            await EnsureBuvidAsync();

            var (code, msg, data) = await GetJsonAsync(
                "https://api.live.bilibili.com/xlive/web-room/v2/index/getRoomPlayInfo",
                new Dictionary<string, string>
                {
                    ["room_id"] = roomId.ToString(),
                    ["no_playurl"] = "0",
                    ["mask"] = "1",
                    ["qn"] = qn.ToString(),   // 0 = 默认档; >0 = 指定档位
                    ["platform"] = "web",
                    ["protocol"] = "0,1",
                    ["format"] = "0,1,2",
                    ["codec"] = "0,1",
                    ["dolby"] = "5",
                    ["panorama"] = "1"
                },
                referer: $"https://live.bilibili.com/{roomId}");
            if (code != 0 || data == null)
                return (false, msg ?? $"请求失败 (code {code})", new List<LiveStreamLine>(), 0, new());

            if (data.Value.TryGetProperty("live_status", out var ls) &&
                ls.ValueKind == JsonValueKind.Number && ls.GetInt32() == 0)
                return (false, "主播还没有开播", new List<LiveStreamLine>(), 0, new());

            var options = new List<(int qn, string label)>();
            var qnLabel = new Dictionary<int, string>();
            if (data.Value.TryGetProperty("playurl_info", out var pi0) &&
                pi0.ValueKind == JsonValueKind.Object &&
                pi0.TryGetProperty("playurl", out var pu0) &&
                pu0.ValueKind == JsonValueKind.Object)
            {
                if (pu0.TryGetProperty("g_qn_desc", out var qd) && qd.ValueKind == JsonValueKind.Array)
                {
                    foreach (var q in qd.EnumerateArray())
                    {
                        var v = (int)GetLong(q, "qn");
                        var desc = GetStr(q, "desc");
                        if (v > 0 && desc.Length > 0) qnLabel[v] = desc;
                    }
                }

                var seen = new HashSet<int>();
                if (pu0.TryGetProperty("stream", out var streams) && streams.ValueKind == JsonValueKind.Array)
                {
                    foreach (var st in streams.EnumerateArray())
                    {
                        if (!st.TryGetProperty("format", out var fmts) || fmts.ValueKind != JsonValueKind.Array)
                            continue;
                        foreach (var fmt in fmts.EnumerateArray())
                        {
                            if (!fmt.TryGetProperty("codec", out var codecs) || codecs.ValueKind != JsonValueKind.Array)
                                continue;
                            foreach (var cd in codecs.EnumerateArray())
                            {
                                if (!cd.TryGetProperty("accept_qn", out var aq) || aq.ValueKind != JsonValueKind.Array)
                                    continue;
                                foreach (var one in aq.EnumerateArray())
                                {
                                    if (one.ValueKind != JsonValueKind.Number) continue;
                                    var v = one.GetInt32();
                                    if (v <= 0 || !seen.Add(v)) continue;
                                    options.Add((v, qnLabel.TryGetValue(v, out var nm) ? nm : "清晰度 " + v));
                                }
                            }
                        }
                    }
                }
            }
            options = options.OrderByDescending(o => o.qn).ToList();

            var lines = ParseLiveStreamLines(data.Value);
            var actualQn = lines.Count > 0 ? lines[0].Qn : 0;
            if (options.Count == 0 && actualQn > 0)
                options.Add((actualQn, qnLabel.TryGetValue(actualQn, out var label) ? label : "清晰度 " + actualQn));
            return lines.Count == 0
                ? (false, "没有取到可用的直播流地址", lines, 0, options)
                : (true, null, lines, actualQn, options);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, new List<LiveStreamLine>(), 0, new());
        }
    }

    private static string? PickLiveUrl(JsonElement data) => PickLiveUrlWithBackups(data).url;

    private static (string? url, List<string> backups, int actualQn) PickLiveUrlWithBackups(JsonElement data)
    {
        var lines = ParseLiveStreamLines(data);
        if (lines.Count == 0) return (null, new List<string>(), 0);
        return (lines[0].Url, lines.Skip(1).Take(6).Select(l => l.Url).ToList(), lines[0].Qn);
    }

    /// <summary>
    /// 从 getRoomPlayInfo 响应中解析并排序全部可用直播线路：
    /// 1) http_stream + flv (AVC 优先，低延迟)
    /// 2) http_stream + flv (HEVC)
    /// 3) http_hls + fmp4 (AVC / HEVC，分片流更抗弱网)
    /// 4) http_hls + ts (AVC / HEVC)
    /// 5) 其他兜底流
    /// </summary>
    public static List<LiveStreamLine> ParseLiveStreamLines(JsonElement data)
    {
        var result = new List<LiveStreamLine>();
        if (!data.TryGetProperty("playurl_info", out var pi) || pi.ValueKind != JsonValueKind.Object)
            return result;
        if (!pi.TryGetProperty("playurl", out var pu) || pu.ValueKind != JsonValueKind.Object)
            return result;
        if (!pu.TryGetProperty("stream", out var streams) || streams.ValueKind != JsonValueKind.Array)
            return result;

        var raw = new List<(int Priority, int GroupSlot, string Protocol, string Format, string Codec, int Qn, string Host, string Url)>();
        var seenUrls = new HashSet<string>(StringComparer.Ordinal);

        foreach (var st in streams.EnumerateArray())
        {
            var protocol = GetStr(st, "protocol_name");
            if (!st.TryGetProperty("format", out var formats) || formats.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var f in formats.EnumerateArray())
            {
                var format = GetStr(f, "format_name");
                if (!f.TryGetProperty("codec", out var codecs) || codecs.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var cd in codecs.EnumerateArray())
                {
                    if (!cd.TryGetProperty("url_info", out var infos) ||
                        infos.ValueKind != JsonValueKind.Array || infos.GetArrayLength() == 0)
                        continue;

                    var codec = GetStr(cd, "codec_name");
                    if (string.IsNullOrWhiteSpace(codec)) codec = "avc";
                    var path = GetStr(cd, "base_url");
                    var q = path.IndexOf('?');
                    if (q >= 0) path = path[..q];
                    if (path.Length == 0) continue;

                    var qn = (int)GetLong(cd, "current_qn");
                    var priority = GetLiveRoutePriority(protocol, format, codec);
                    var slot = 0;

                    foreach (var ui in infos.EnumerateArray())
                    {
                        var host = GetStr(ui, "host");
                        if (host.Length == 0) continue;
                        var extra = GetStr(ui, "extra");
                        if (extra.Length > 0 && !extra.StartsWith('?')) extra = "?" + extra;
                        var full = host + path + extra;
                        if (!seenUrls.Add(full)) continue;
                        if (slot >= 4) break; // 每组协议+封装+编码最多保留 4 条 CDN，保持菜单清爽
                        raw.Add((priority, slot, protocol, format, codec, qn, host, full));
                        slot++;
                    }
                }
            }
        }

        if (raw.Count == 0) return result;

        var ordered = raw
            .OrderBy(r => r.Priority)
            .ThenBy(r => r.GroupSlot)
            .Take(10)
            .ToList();

        var hasHevc = ordered.Any(r => string.Equals(r.Codec, "hevc", StringComparison.OrdinalIgnoreCase));

        for (var i = 0; i < ordered.Count; i++)
        {
            var r = ordered[i];
            var idx = i + 1;
            var hostTag = FormatLiveHostTag(r.Host);
            var protoDesc = (r.Protocol, r.Format) switch
            {
                ("http_stream", "flv") => r.GroupSlot == 0 && idx == 1 ? "FLV 低延迟" : "FLV",
                ("http_hls", "fmp4") => "HLS 抗弱网 · fMP4",
                ("http_hls", "ts") => "HLS 抗弱网 · TS",
                _ => $"{r.Format.ToUpperInvariant()}"
            };
            var detailParts = new List<string>();
            if (hasHevc || string.Equals(r.Codec, "hevc", StringComparison.OrdinalIgnoreCase))
                detailParts.Add(r.Codec.ToUpperInvariant());
            if (!string.IsNullOrEmpty(hostTag))
                detailParts.Add(hostTag);
            var suffix = detailParts.Count > 0 ? $" ({string.Join(" · ", detailParts)})" : "";

            result.Add(new LiveStreamLine
            {
                Index = idx,
                Key = $"{r.Protocol}:{r.Format}:{r.Codec}:{r.GroupSlot}",
                Url = r.Url,
                Host = r.Host,
                HostTag = hostTag,
                Protocol = r.Protocol,
                Format = r.Format,
                Codec = r.Codec,
                Qn = r.Qn,
                ShortLabel = $"线路 {idx}",
                DisplayLabel = $"线路 {idx} · {protoDesc}{suffix}"
            });
        }

        return result;
    }

    private static int GetLiveRoutePriority(string protocol, string format, string codec)
    {
        var isHevc = string.Equals(codec, "hevc", StringComparison.OrdinalIgnoreCase);
        return (protocol, format, isHevc) switch
        {
            ("http_stream", "flv", false) => 0,
            ("http_stream", "flv", true) => 1,
            ("http_hls", "fmp4", false) => 2,
            ("http_hls", "fmp4", true) => 3,
            ("http_hls", "ts", false) => 4,
            ("http_hls", "ts", true) => 5,
            _ => 9
        };
    }

    private static string FormatLiveHostTag(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return "";
        var s = host.Trim();
        if (Uri.TryCreate(s, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
            s = uri.Host;
        foreach (var suffix in new[] { ".bilivideo.com", ".bilivideo.cn", ".hdslb.com", ".biliapi.net" })
        {
            if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                s = s[..^suffix.Length];
                break;
            }
        }
        var dblDash = s.IndexOf("--", StringComparison.Ordinal);
        if (dblDash >= 0 && dblDash + 2 < s.Length)
            s = s[(dblDash + 2)..];
        if (s.StartsWith("cn-", StringComparison.OrdinalIgnoreCase) && s.Length > 5)
            s = s[3..];
        return s.Length > 18 ? s[..18] : s;
    }

}
