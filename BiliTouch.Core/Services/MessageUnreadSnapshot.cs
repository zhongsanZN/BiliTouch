namespace BiliTouch.Services;

public sealed record MessageUnreadSnapshot(int? Private = null, int? Reply = null, int? At = null, int? Like = null);
