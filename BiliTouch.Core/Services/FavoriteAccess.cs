using System.Text.Json;

namespace BiliTouch.Services;

public readonly record struct FavoriteAccess(int Privacy, bool IsProtected)
{
    public static FavoriteAccess Read(JsonElement folder)
    {
        if (folder.ValueKind != JsonValueKind.Object || !folder.TryGetProperty("attr", out var raw) ||
            !long.TryParse(raw.ToString(), out long flags) || flags < 0) return new(-1, true);
        int privacy = (int)(flags & 1);
        if (folder.TryGetProperty("privacy", out var p) && p.ToString() != privacy.ToString())
            return new(-1, true);
        bool isDefault = (flags & 2) == 0 ||
            (folder.TryGetProperty("is_default", out var d) && (d.ValueKind == JsonValueKind.True || d.ToString() == "1"));
        return new(privacy, isDefault);
    }
}
