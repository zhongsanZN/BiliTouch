using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.Helpers;

namespace BiliTouch.Services;

public partial class ApiClient
{
    private readonly object _liveEmoteCacheGate = new();
    private string _liveEmoteCacheKey = "";
    private List<LiveEmotePackage>? _cachedLiveEmotePackages;
    private Dictionary<string, CommentEmote> _liveInlineEmoteLookup = new(StringComparer.Ordinal);

    public async Task<(bool ok, string? error, LiveRoomDetails? room)> GetLiveRoomDetailsAsync(long roomId)
    {
        if (roomId <= 0) return (false, "直播间号无效", null);
        await EnsureBuvidAsync();
        var query = new Dictionary<string, string> { ["room_id"] = roomId.ToString() };
        var (code, error, data) = await GetJsonAsync("https://api.live.bilibili.com/xlive/web-room/v1/index/getInfoByRoom", query,
            sign: true, allowRetry: false, referer: $"https://live.bilibili.com/{roomId}", riskRetries: 0);
        if (code == 0 && data.HasValue)
        {
            var root = data.Value; var room = LiveJson.Object(root, "room_info");
            var anchor = LiveJson.Object(LiveJson.Object(root, "anchor_info"), "base_info");
            var sc = new List<LiveChatEntry>();
            var scInfo = LiveJson.Object(root, "super_chat_info");
            if (scInfo.ValueKind == JsonValueKind.Object && scInfo.TryGetProperty("message_list", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var item in list.EnumerateArray()) { try { sc.Add(LiveChatEntry.ParseSuperChat(item)); } catch { } }
            return (true, null, new LiveRoomDetails
            {
                RoomId = LiveJson.Number(room, "room_id") is > 0 and var real ? real : roomId,
                UserId = LiveJson.Number(room, "uid"), Title = LiveJson.Text(room, "title"), Anchor = LiveJson.Text(anchor, "uname"),
                Face = LiveJson.Text(anchor, "face"), Area = LiveJson.Text(room, "area_name"), LiveStatus = (int)LiveJson.Number(room, "live_status"),
                Announcement = LivePlainText(LiveJson.Text(LiveJson.Object(root, "room_news"), "content")),
                Watched = LiveJson.Text(LiveJson.Object(root, "watched_show"), "text_large"),
                Followed = LiveJson.Number(LiveJson.Object(root, "relation_info"), "attention") == 1, SuperChats = sc
            });
        }
        // The old public room endpoint often remains readable when the richer web endpoint is blocked.
        var fallback = await GetJsonAsync("https://api.live.bilibili.com/room/v1/Room/get_info", query, allowRetry: false,
            referer: $"https://live.bilibili.com/{roomId}", riskRetries: 0);
        if (fallback.code != 0 || !fallback.data.HasValue) return (false, error ?? fallback.msg ?? "直播间信息暂时无法获取", null);
        var value = fallback.data.Value; var uid = LiveJson.Number(value, "uid");
        var user = await GetJsonAsync("https://api.live.bilibili.com/live_user/v1/Master/info", new() { ["uid"] = uid.ToString() },
            allowRetry: false, referer: $"https://live.bilibili.com/{roomId}", riskRetries: 0);
        var userInfo = user.data.HasValue ? LiveJson.Object(user.data.Value, "info") : default;
        return (true, null, new LiveRoomDetails
        {
            RoomId = LiveJson.Number(value, "room_id") is > 0 and var fallbackRoom ? fallbackRoom : roomId, UserId = uid,
            Title = LiveJson.Text(value, "title"), Anchor = LiveJson.Text(userInfo, "uname"), Face = LiveJson.Text(userInfo, "face"),
            Area = LiveJson.Text(value, "area_name"), LiveStatus = (int)LiveJson.Number(value, "live_status"), Announcement = LivePlainText(LiveJson.Text(value, "description"))
        });
    }

    private static string LivePlainText(string value) => System.Net.WebUtility.HtmlDecode(
        System.Text.RegularExpressions.Regex.Replace(value, "<[^>]+>", " ", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(100))).Trim();

    /// <summary>获取直播间可用表情包（通用小表情、通用大表情、房间专属、粉丝团/大航海与已解锁收藏集/装扮直播表情）。</summary>
    public async Task<(bool ok, string? err, List<LiveEmotePackage> packages)> GetLiveEmoticonsAsync(long roomId, bool forceRefresh = false)
    {
        if (roomId <= 0) return (false, "直播间号无效", new List<LiveEmotePackage>());
        if (!SessionManager.Instance.HasLogin)
            return (false, "登录后可使用通用表情、房间专属与收藏集表情", new List<LiveEmotePackage>());

        var cacheKey = (SessionManager.Instance.Current.DedeUserID ?? "") + "|" + roomId;
        lock (_liveEmoteCacheGate)
        {
            if (!forceRefresh && _cachedLiveEmotePackages != null && _liveEmoteCacheKey == cacheKey)
                return (true, null, _cachedLiveEmotePackages);
        }

        await EnsureBuvidAsync();
        var (code, msg, data) = await GetJsonAsync(
            "https://api.live.bilibili.com/xlive/web-ucenter/v2/emoticon/GetEmoticons",
            new Dictionary<string, string>
            {
                ["platform"] = "pc",
                ["room_id"] = roomId.ToString()
            },
            sign: false, allowRetry: false, referer: $"https://live.bilibili.com/{roomId}", riskRetries: 0);

        if (code != 0 || !data.HasValue)
            return (false, string.IsNullOrWhiteSpace(msg) ? $"获取直播表情失败 (code {code})" : msg, new List<LiveEmotePackage>());

        var (packages, inlineLookup) = ParseLiveEmoticonsJson(data.Value);
        lock (_liveEmoteCacheGate)
        {
            _cachedLiveEmotePackages = packages;
            _liveEmoteCacheKey = cacheKey;
            foreach (var kv in inlineLookup)
                _liveInlineEmoteLookup[kv.Key] = kv.Value;
        }
        return (true, null, packages);
    }

    internal static (List<LiveEmotePackage> packages, Dictionary<string, CommentEmote> inlineLookup) ParseLiveEmoticonsJson(JsonElement data)
    {
        var packages = new List<LiveEmotePackage>();
        var inlineLookup = new Dictionary<string, CommentEmote>(StringComparer.Ordinal);
        if (data.ValueKind != JsonValueKind.Object) return (packages, inlineLookup);
        if (!data.TryGetProperty("data", out var pkgArr) || pkgArr.ValueKind != JsonValueKind.Array)
            return (packages, inlineLookup);

        foreach (var p in pkgArr.EnumerateArray())
        {
            if (p.ValueKind != JsonValueKind.Object) continue;
            var pkgId = (int)LiveJson.Number(p, "pkg_id");
            var pkgName = LiveJson.Text(p, "pkg_name");
            var pkgType = (int)LiveJson.Number(p, "pkg_type");
            var pkgPerm = (int)LiveJson.Number(p, "pkg_perm");
            var cover = UrlUtil.Normalize(LiveJson.Text(p, "current_cover"));
            var desc = LiveJson.Text(p, "pkg_descript");

            var items = new List<LiveEmoteItem>();
            var anyUnlocked = false;
            if (p.TryGetProperty("emoticons", out var emArr) && emArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var em in emArr.EnumerateArray())
                {
                    if (em.ValueKind != JsonValueKind.Object) continue;
                    var emoji = LiveJson.Text(em, "emoji");
                    var unique = LiveJson.Text(em, "emoticon_unique");
                    var url = UrlUtil.Normalize(LiveJson.Text(em, "url"));
                    if (string.IsNullOrWhiteSpace(emoji) && string.IsNullOrWhiteSpace(unique)) continue;

                    var perm = (int)LiveJson.Number(em, "perm");
                    var unlocked = perm == 1 || (perm == 0 && pkgPerm == 1 && !em.TryGetProperty("perm", out _));
                    if (unlocked) anyUnlocked = true;
                    var bulge = LiveJson.Number(em, "bulge_display") == 1;
                    var item = new LiveEmoteItem
                    {
                        EmoticonId = (int)LiveJson.Number(em, "emoticon_id"),
                        PackageId = pkgId,
                        PackageType = pkgType,
                        Emoji = emoji,
                        Description = LiveJson.Text(em, "descript"),
                        Url = url,
                        EmoticonUnique = unique,
                        Width = (int)LiveJson.Number(em, "width"),
                        Height = (int)LiveJson.Number(em, "height"),
                        Perm = perm,
                        Unlocked = unlocked,
                        UnlockShowText = LiveJson.Text(em, "unlock_show_text"),
                        BulgeDisplay = bulge,
                        InPlayerArea = LiveJson.Number(em, "in_player_area") == 1,
                        IsDynamic = LiveJson.Number(em, "is_dynamic") == 1
                    };
                    items.Add(item);

                    if (item.IsInlineText && !string.IsNullOrWhiteSpace(emoji) && !string.IsNullOrWhiteSpace(url))
                    {
                        inlineLookup[emoji] = new CommentEmote
                        {
                            Url = url,
                            GifUrl = item.IsDynamic ? url : "",
                            Size = 1
                        };
                    }
                }
            }

            if (items.Count == 0) continue;
            if (string.IsNullOrWhiteSpace(cover)) cover = items[0].Url;

            packages.Add(new LiveEmotePackage
            {
                PkgId = pkgId,
                PkgName = string.IsNullOrWhiteSpace(pkgName) ? $"表情包 {pkgId}" : pkgName,
                PkgType = pkgType,
                PkgPerm = pkgPerm,
                CoverUrl = cover,
                Description = desc,
                Unlocked = pkgPerm == 1 || anyUnlocked,
                Emotes = items
            });
        }

        return (packages, inlineLookup);
    }

    /// <summary>为本地回显或历史弹幕补全直播间已知的内联 [表情] 图片字典。</summary>
    public void PopulateLiveKnownEmotes(LiveChatEntry? entry)
    {
        if (entry == null || string.IsNullOrEmpty(entry.Text) || !entry.Text.Contains('[')) return;
        Dictionary<string, CommentEmote> liveCopy;
        Dictionary<string, CommentEmote>? replyLookup;
        lock (_liveEmoteCacheGate)
        {
            liveCopy = new Dictionary<string, CommentEmote>(_liveInlineEmoteLookup, StringComparer.Ordinal);
        }
        lock (_emoteCacheGate)
        {
            replyLookup = _cachedEmoteLookup;
        }

        var text = entry.Text;
        var idx = 0;
        while (idx < text.Length)
        {
            var open = text.IndexOf('[', idx);
            if (open < 0) break;
            var close = text.IndexOf(']', open + 1);
            if (close < 0) break;
            var nextOpen = text.IndexOf('[', open + 1);
            if (nextOpen > open && nextOpen < close) { idx = nextOpen; continue; }
            if (close - open <= 40)
            {
                var token = text.Substring(open, close - open + 1);
                if (!entry.Emotes.ContainsKey(token))
                {
                    if (liveCopy.TryGetValue(token, out var liveEm))
                        entry.Emotes[token] = liveEm;
                    else if (replyLookup != null && replyLookup.TryGetValue(token, out var repEm))
                        entry.Emotes[token] = repEm;
                }
            }
            idx = close + 1;
        }
    }

    /// <summary>拉取当前账号在目标直播间的弹幕字数上限、身份与默认弹幕颜色/位置。</summary>
    public async Task<LiveUserDanmakuConfig> GetLiveUserInfoAsync(long roomId)
    {
        if (roomId <= 0 || !SessionManager.Instance.HasLogin)
            return new LiveUserDanmakuConfig();
        try
        {
            await EnsureBuvidAsync();
            var (code, _, data) = await GetJsonAsync(
                "https://api.live.bilibili.com/xlive/web-room/v1/index/getInfoByUser",
                new Dictionary<string, string> { ["room_id"] = roomId.ToString() },
                sign: false, allowRetry: false, referer: $"https://live.bilibili.com/{roomId}", riskRetries: 0);
            if (code != 0 || !data.HasValue) return new LiveUserDanmakuConfig();
            return ParseLiveUserDanmakuConfig(data.Value);
        }
        catch
        {
            return new LiveUserDanmakuConfig();
        }
    }

    internal static LiveUserDanmakuConfig ParseLiveUserDanmakuConfig(JsonElement data)
    {
        var prop = LiveJson.Object(data, "property");
        var danmu = LiveJson.Object(prop, "danmu");
        var len = (int)LiveJson.Number(danmu, "length");
        var color = (uint)Math.Clamp(LiveJson.Number(danmu, "color"), 0, 0xFFFFFF);
        var mode = (int)LiveJson.Number(danmu, "mode");
        var info = LiveJson.Object(data, "info");
        var medal = LiveJson.Object(LiveJson.Object(data, "medal"), "curr_weared");

        return new LiveUserDanmakuConfig
        {
            MaxLength = len is >= 10 and <= 100 ? len : 20,
            CurrentColor = color > 0 ? color : 0xFFFFFFu,
            CurrentMode = mode is 1 or 4 or 5 ? mode : 1,
            IsRoomAdmin = LiveJson.Number(info, "is_room_admin") == 1,
            GuardLevel = (int)LiveJson.Number(medal, "guard_level"),
            MedalName = LiveJson.Text(medal, "medal_name"),
            MedalLevel = (int)LiveJson.Number(medal, "level")
        };
    }

    public async Task<List<LiveChatEntry>> GetRecentLiveMessagesAsync(long roomId)
    {
        var result = new List<LiveChatEntry>();
        var response = await GetJsonAsync("https://api.live.bilibili.com/xlive/web-room/v1/dM/gethistory", new() { ["roomid"] = roomId.ToString() },
            allowRetry: false, referer: $"https://live.bilibili.com/{roomId}", riskRetries: 0);
        if (response.code != 0 || !response.data.HasValue || !response.data.Value.TryGetProperty("room", out var list) || list.ValueKind != JsonValueKind.Array) return result;
        foreach (var item in list.EnumerateArray())
        {
            var emotes = ParseLiveEmotsObject(item);
            var stickerUrl = "";
            var stickerUnique = "";
            var stickerW = 0;
            var stickerH = 0;
            if (item.TryGetProperty("emoticon", out var emoObj) && emoObj.ValueKind == JsonValueKind.Object)
            {
                stickerUrl = UrlUtil.Normalize(LiveJson.Text(emoObj, "url"));
                stickerUnique = LiveJson.Text(emoObj, "emoticon_unique");
                stickerW = (int)LiveJson.Number(emoObj, "width");
                stickerH = (int)LiveJson.Number(emoObj, "height");
            }

            var medal = "";
            if (item.TryGetProperty("medal", out var mArr) && mArr.ValueKind == JsonValueKind.Array && mArr.GetArrayLength() >= 2)
            {
                var ml = mArr[0].ValueKind == JsonValueKind.Number ? mArr[0].GetInt32() : 0;
                var mn = mArr[1].ValueKind == JsonValueKind.String ? mArr[1].GetString() ?? "" : "";
                if (ml > 0 && mn.Length > 0) medal = $"{mn} {ml}";
            }

            var isAdmin = LiveJson.Number(item, "isadmin") == 1;
            var guard = (int)LiveJson.Number(item, "guard_level");
            var badge = isAdmin ? "房管" : guard switch { 1 => "总督", 2 => "提督", 3 => "舰长", _ => "最近发言" };

            result.Add(new LiveChatEntry
            {
                Id = LiveJson.Text(item, "id"),
                User = LiveJson.Text(item, "nickname"),
                UserId = LiveJson.Number(item, "uid"),
                Text = LiveJson.Text(item, "text"),
                Medal = medal,
                Badge = badge,
                IsAdmin = isAdmin,
                GuardLevel = guard,
                EmoticonUrl = stickerUrl,
                EmoticonUnique = stickerUnique,
                EmoticonWidth = stickerW,
                EmoticonHeight = stickerH,
                Emotes = emotes,
                Kind = LiveChatKind.Danmaku
            });
        }
        return result;
    }

    internal static Dictionary<string, CommentEmote> ParseLiveEmotsObject(JsonElement container)
    {
        var map = new Dictionary<string, CommentEmote>(StringComparer.Ordinal);
        if (container.ValueKind != JsonValueKind.Object) return map;
        if (!container.TryGetProperty("emots", out var emots) || emots.ValueKind != JsonValueKind.Object) return map;
        foreach (var prop in emots.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object) continue;
            var url = UrlUtil.Normalize(LiveJson.Text(prop.Value, "url"));
            if (string.IsNullOrWhiteSpace(url)) continue;
            var key = !string.IsNullOrWhiteSpace(prop.Name) ? prop.Name : LiveJson.Text(prop.Value, "emoji");
            if (string.IsNullOrWhiteSpace(key)) continue;
            var isDynamic = LiveJson.Number(prop.Value, "is_dynamic") == 1;
            var w = (int)LiveJson.Number(prop.Value, "width");
            map[key] = new CommentEmote
            {
                Url = url,
                GifUrl = isDynamic ? url : "",
                Size = w >= 60 ? 2 : 1
            };
        }
        return map;
    }

    public Task<(bool ok, string? err)> SendLiveMessageAsync(long roomId, string text)
        => SendLiveMessageAsync(roomId, text, color: 0xFFFFFFu, mode: 1, fontSize: 25, dmType: 0, replyMid: 0);

    public async Task<(bool ok, string? err)> SendLiveMessageAsync(
        long roomId,
        string text,
        uint color = 0xFFFFFFu,
        int mode = 1,
        int fontSize = 25,
        int dmType = 0,
        long replyMid = 0)
    {
        text = text.Trim();
        if (!SessionManager.Instance.HasLogin) return (false, "请先登录后再发言");
        if (roomId <= 0 || text.Length == 0 || text.Length > 100) return (false, "请输入 1–100 字的弹幕");
        var safeMode = mode is 1 or 4 or 5 ? mode : 1;
        var safeSize = fontSize is 18 or 25 or 36 ? fontSize : 25;
        var safeColor = color & 0xFFFFFFu;
        var jct = SessionManager.Instance.Current.BiliJct ?? "";

        var form = new Dictionary<string, string>
        {
            ["roomid"] = roomId.ToString(),
            ["msg"] = text,
            ["color"] = safeColor.ToString(),
            ["fontsize"] = safeSize.ToString(),
            ["mode"] = safeMode.ToString(),
            ["rnd"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(),
            ["bubble"] = "0",
            ["csrf"] = jct,
            ["csrf_token"] = jct
        };
        if (dmType == 1)
        {
            form["dm_type"] = "1";
            form["emoticonOptions"] = "{\"dm_type\":1}";
        }
        if (replyMid > 0)
        {
            form["reply_mid"] = replyMid.ToString();
            form["reply_attr"] = "0";
        }

        var result = await PostFormAsync("https://api.live.bilibili.com/msg/send", form, $"https://live.bilibili.com/{roomId}");
        if (!result.ok)
            return (false, MapLiveSendError(result.err));
        return result;
    }

    internal static string MapLiveSendError(string? err)
    {
        if (string.IsNullOrWhiteSpace(err)) return "发送弹幕失败";
        var s = err.Trim();
        return s.ToLowerInvariant() switch
        {
            "f" or "fire" => "弹幕包含直播间敏感词或屏蔽词，未能发出",
            "k" => "弹幕触发直播间关键词屏蔽",
            "msg in 1s" => "发言过于频繁，请稍后再试",
            "msg repeat" => "请勿重复发送相同弹幕",
            "max limit exceeded" => "弹幕超出当前房间字数上限",
            _ => FriendlyRiskMessage(s)
        };
    }
}
