using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Text.Json;

namespace BiliTouch.Models;

public enum LiveChatKind { Danmaku, System, SuperChat }

public sealed class LiveChatEntry : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Id { get; init; } = "";
    public long UserId { get; init; }
    public string User { get; init; } = "";
    public string Text { get; init; } = "";
    public string Medal { get; init; } = "";
    public string Badge { get; init; } = "";
    public uint Color { get; init; } = 0xFFFFFF;
    public int Mode { get; init; } = 1;
    public int GuardLevel { get; init; } // 1=总督, 2=提督, 3=舰长
    public bool IsAdmin { get; init; }
    public bool IsSelf { get; init; }
    public string ReplyUserName { get; init; } = "";
    public long ReplyMid { get; init; }
    /// <summary>大表情/房间专属/收藏集贴纸图片 URL（dm_type=1 或 info[0][13].url）。</summary>
    public string EmoticonUrl { get; init; } = "";
    public int EmoticonWidth { get; init; }
    public int EmoticonHeight { get; init; }
    public string EmoticonUnique { get; init; } = "";
    public bool IsSticker => !string.IsNullOrWhiteSpace(EmoticonUrl);
    /// <summary>文字弹幕内嵌的 [表情] 字典（来自 info[0][15].extra.emots 或 gethistory.emots）。</summary>
    public Dictionary<string, CommentEmote> Emotes { get; init; } = new(StringComparer.Ordinal);
    public LiveChatKind Kind { get; init; }
    public int Price { get; init; }
    private string? _timeText;
    private string? _identity;
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;
    public DateTimeOffset ExpiresAt { get; init; }
    public string TimeText => _timeText ??= Timestamp.ToLocalTime().ToString("HH:mm:ss");
    public string Identity => _identity ??= (Badge.Length > 0 && Medal.Length > 0
        ? Badge + " · " + Medal
        : Badge.Length > 0 ? Badge : Medal);
    public string PriceText => Price > 0 ? $"¥{Price}" : "SC";
    public bool IsExpired => ExpiresAt <= DateTimeOffset.UtcNow;
    public string RemainingText => IsExpired ? "已结束" : TimeSpan.FromSeconds(Math.Ceiling((ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds)).ToString(ExpiresAt - DateTimeOffset.UtcNow >= TimeSpan.FromHours(1) ? @"h\:mm\:ss" : @"mm\:ss");
    public void RefreshClock() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RemainingText)));

    public static LiveChatEntry ParseSuperChat(JsonElement data)
    {
        var info = data.TryGetProperty("user_info", out var user) ? user : data;
        long end = LiveJson.Number(data, "end_time");
        if (end <= 0) end = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + Math.Clamp(LiveJson.Number(data, "time"), 1, 7200);
        return new LiveChatEntry
        {
            Kind = LiveChatKind.SuperChat, Id = LiveJson.Text(data, "id"), UserId = LiveJson.Number(data, "uid"),
            User = LiveJson.Text(info, "uname"), Text = LiveJson.Text(data, "message"),
            Price = (int)Math.Clamp(LiveJson.Number(data, "price"), 0, 1000000),
            ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(end, 0, 253402300799))
        };
    }
}

/// <summary>B 站直播间表情包分组（来自 /xlive/web-ucenter/v2/emoticon/GetEmoticons）。</summary>
public sealed class LiveEmotePackage
{
    public int PkgId { get; init; }
    public string PkgName { get; init; } = "";
    /// <summary>1=通用大表情, 2=房间专属/粉丝团/大航海, 3=通用文字小表情([花]/[dog]等), 4/5+=装扮/收藏集/UP主充电表情包。</summary>
    public int PkgType { get; init; }
    public int PkgPerm { get; init; }
    public string CoverUrl { get; init; } = "";
    public string Description { get; init; } = "";
    public bool Unlocked { get; init; } = true;
    public List<LiveEmoteItem> Emotes { get; init; } = new();

    public bool IsInlinePackage => PkgType == 3;
    public bool IsRoomExclusive => PkgType == 2;
    public bool IsCollection => PkgType >= 4
        || PkgName.Contains("收藏集", StringComparison.Ordinal)
        || PkgName.Contains("装扮", StringComparison.Ordinal)
        || PkgName.Contains("充电", StringComparison.Ordinal);

    public string CategoryTag => PkgType switch
    {
        3 => "inline",
        2 => "room",
        1 => "official",
        _ => "suite"
    };
}

/// <summary>B 站直播间单个表情项（支持文字混排小表情与 dm_type=1 独立大表情/收藏集贴纸）。</summary>
public sealed class LiveEmoteItem
{
    public int EmoticonId { get; init; }
    public int PackageId { get; init; }
    public int PackageType { get; init; }
    public string Emoji { get; init; } = "";
    public string Description { get; init; } = "";
    public string Url { get; init; } = "";
    public string EmoticonUnique { get; init; } = "";
    public int Width { get; init; }
    public int Height { get; init; }
    public int Perm { get; init; }
    public bool Unlocked { get; init; } = true;
    public string UnlockShowText { get; init; } = "";
    public bool BulgeDisplay { get; init; }
    public bool InPlayerArea { get; init; }
    public bool IsDynamic { get; init; }

    /// <summary>
    /// true = 文字混排表情（点击插入输入框如 [花]/[dog]，随文字一起以 dm_type=0 发送）；
    /// false = 独立大表情/房间专属/收藏集贴纸（点击直接以 dm_type=1 + msg=emoticon_unique 发送）。
    /// </summary>
    public bool IsInlineText =>
        PackageType == 3
        || (!BulgeDisplay
            && Emoji.StartsWith("[", StringComparison.Ordinal)
            && Emoji.EndsWith("]", StringComparison.Ordinal)
            && EmoticonUnique.StartsWith("emoji_", StringComparison.OrdinalIgnoreCase));

    public string DisplayLabel => !string.IsNullOrWhiteSpace(Description) ? Description : Emoji;
}

/// <summary>当前用户在目标直播间的弹幕能力配置（字数上限、房管/航海身份、当前颜色与模式）。</summary>
public sealed class LiveUserDanmakuConfig
{
    public int MaxLength { get; init; } = 20;
    public uint CurrentColor { get; init; } = 0xFFFFFF;
    public int CurrentMode { get; init; } = 1;
    public bool IsRoomAdmin { get; init; }
    public int GuardLevel { get; init; }
    public string MedalName { get; init; } = "";
    public int MedalLevel { get; init; }
}

public sealed class LiveRoomDetails
{
    public long RoomId { get; init; }
    public long UserId { get; init; }
    public string Title { get; init; } = "";
    public string Anchor { get; init; } = "";
    public string Face { get; init; } = "";
    public string Area { get; init; } = "";
    public string Announcement { get; init; } = "";
    public string Watched { get; init; } = "";
    public int LiveStatus { get; init; }
    public bool Followed { get; init; }
    public List<LiveChatEntry> SuperChats { get; init; } = new();
}

/// <summary>直播间可选播放线路（区分 FLV 低延迟 / HLS 抗弱网、AVC/HEVC 编码与具体 CDN 节点）。</summary>
public sealed class LiveStreamLine
{
    public int Index { get; init; }
    /// <summary>用于跨清晰度切换或刷新后匹配用户偏好线路的稳定键，例如 "http_stream:flv:avc:0"。</summary>
    public string Key { get; init; } = "";
    public string Url { get; init; } = "";
    public string Host { get; init; } = "";
    public string HostTag { get; init; } = "";
    public string Protocol { get; init; } = "";
    public string Format { get; init; } = "";
    public string Codec { get; init; } = "";
    public int Qn { get; init; }
    /// <summary>底部控制栏紧凑文案，如 "线路 1"、"线路 2"。</summary>
    public string ShortLabel { get; init; } = "";
    /// <summary>菜单完整说明文案，如 "线路 1 · FLV 低延迟 (AVC · gotcha208)"。</summary>
    public string DisplayLabel { get; init; } = "";

    public bool IsHls => string.Equals(Protocol, "http_hls", StringComparison.OrdinalIgnoreCase);

    /// <summary>在新的线路列表中按偏好键优先精确匹配，其次匹配同协议+同封装，回退到第 0 条。</summary>
    public static int MatchPreferredIndex(IReadOnlyList<LiveStreamLine> lines, string? preferredKey)
    {
        if (lines == null || lines.Count == 0) return -1;
        if (string.IsNullOrWhiteSpace(preferredKey)) return 0;

        for (var i = 0; i < lines.Count; i++)
            if (string.Equals(lines[i].Key, preferredKey, StringComparison.OrdinalIgnoreCase))
                return i;

        var parts = preferredKey.Split(':');
        if (parts.Length >= 3)
        {
            for (var i = 0; i < lines.Count; i++)
                if (string.Equals(lines[i].Protocol, parts[0], StringComparison.OrdinalIgnoreCase)
                    && string.Equals(lines[i].Format, parts[1], StringComparison.OrdinalIgnoreCase)
                    && string.Equals(lines[i].Codec, parts[2], StringComparison.OrdinalIgnoreCase))
                    return i;
        }
        if (parts.Length >= 2)
        {
            for (var i = 0; i < lines.Count; i++)
                if (string.Equals(lines[i].Protocol, parts[0], StringComparison.OrdinalIgnoreCase)
                    && string.Equals(lines[i].Format, parts[1], StringComparison.OrdinalIgnoreCase))
                    return i;
        }
        return 0;
    }
}

internal static class LiveJson
{
    public static string Text(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v)
        ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : "" : "";
    public static long Number(JsonElement e, string key) => long.TryParse(Text(e, key), out var n) ? n : 0;
    public static JsonElement Object(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Object ? v : default;
}
