using System;
using System.Collections.Generic;
using BiliTouch.Models;
using BiliTouch.Services;

namespace BiliTouch.WinUI.Services;

/// <summary>
/// 全局页面/窗口调度中心：统一承接所有页面与卡片的视频起播、直播间、UP 主页、搜索、分区、番剧、动态详情、专栏、图库预览、登录与 Toast。
/// </summary>
public static class AppShell
{
    public static Action<string>? ShowToastHandler { get; set; }
    public static Action<VideoItem>? OpenVideoItemHandler { get; set; }
    public static Func<WatchLaterQueue, Task>? PlayWatchLaterHandler { get; set; }
    public static Task PlayWatchLaterAsync(WatchLaterQueue queue) =>
        queue.Items.Count > 0 && PlayWatchLaterHandler != null ? PlayWatchLaterHandler(queue) : Task.CompletedTask;
    public static Action<string, string?, long, long>? OpenBvidHandler { get; set; }
    public static Action<string, string?>? OpenLocalVideoHandler { get; set; }
    public static Action<OfflineEntry>? OpenOfflineEntryHandler { get; set; }
    public static Action<long, string?>? OpenLiveRoomHandler { get; set; }
    public static Action<long, string?>? OpenUserSpaceHandler { get; set; }
    public static Action<long, string, bool>? OpenUserRelationsHandler { get; set; }
    public static Action<string>? OpenSearchHandler { get; set; }
    public static Action<int, string>? OpenRegionHandler { get; set; }
    public static Action<long, long>? OpenBangumiHandler { get; set; }
    public static Action<DynamicItem>? OpenDynamicDetailHandler { get; set; }
    public static Action<string, string?>? OpenArticleHandler { get; set; }
    public static Action<IReadOnlyList<string>, int>? OpenImagePreviewHandler { get; set; }
    public static Action? OpenLoginHandler { get; set; }
    public static Action? OpenMessagesHandler { get; set; }
    public static Action<string, string?>? OpenBrowserHandler { get; set; }
    public static Action? OpenDynamicPublishHandler { get; set; }

    public static void ShowToast(string message) => ShowToastHandler?.Invoke(message);
    public static void OpenVideo(VideoItem item)
    {
        if (item.IsLive && item.RoomId > 0)
        {
            OpenLiveRoom(item.RoomId, item.Title);
            return;
        }
        OpenVideoItemHandler?.Invoke(item);
    }

    public static void OpenBvid(string bvid, string? title = null, long cid = 0, long epId = 0) =>
        OpenBvidHandler?.Invoke(bvid, title, cid, epId);

    public static void OpenLocalVideo(string path, string? title = null) =>
        OpenLocalVideoHandler?.Invoke(path, title);

    public static void OpenOffline(OfflineEntry entry) =>
        OpenOfflineEntryHandler?.Invoke(entry);

    public static void OpenLiveRoom(long roomId, string? title = null) =>
        OpenLiveRoomHandler?.Invoke(roomId, title);

    public static void OpenUserSpace(long mid, string? name = null)
    {
        if (mid > 0) OpenUserSpaceHandler?.Invoke(mid, name);
    }

    public static void OpenUserRelations(long mid, string name, bool showFollowers) =>
        OpenUserRelationsHandler?.Invoke(mid, name, showFollowers);

    public static void OpenSearch(string query) => OpenSearchHandler?.Invoke(query);
    public static void OpenRegion(int tid, string name) => OpenRegionHandler?.Invoke(tid, name);
    public static void OpenBangumi(long seasonId, long epId = 0) => OpenBangumiHandler?.Invoke(seasonId, epId);
    public static void OpenDynamicDetail(DynamicItem item) => OpenDynamicDetailHandler?.Invoke(item);
    public static void OpenArticle(string cvOrOpusId, string? title = null) => OpenArticleHandler?.Invoke(cvOrOpusId, title);
    public static void OpenImagePreview(IReadOnlyList<string> urls, int index = 0) => OpenImagePreviewHandler?.Invoke(urls, index);
    public static void OpenImagePreview(string url) => OpenImagePreviewHandler?.Invoke([url], 0);
    public static void OpenLogin() => OpenLoginHandler?.Invoke();
    public static void OpenMessages() => OpenMessagesHandler?.Invoke();
    public static void OpenBrowser(string url, string? title = null) => OpenBrowserHandler?.Invoke(url, title);
    public static void OpenDynamicPublish() => OpenDynamicPublishHandler?.Invoke();
}
