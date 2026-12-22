using BiliTouch.Helpers;
using BiliTouch.Services;

namespace BiliTouch;

/// <summary>全局服务入口(简易服务容器)</summary>
public static class Svc
{
    public static ThemeService Theme => ThemeService.Instance;
    public static SettingsStore Settings => CoreSvc.Settings;
    public static SessionManager Session => CoreSvc.Session;
    public static SearchHistoryService SearchHistory => CoreSvc.SearchHistory;
    public static ToastService Toast => ToastService.Instance;
    /// <summary>下载进度中心: 同时下多个视频时合并成一条稳定进度, 见 issue #38</summary>
    public static DownloadProgressService DownloadProgress => CoreSvc.DownloadProgress;
    public static ApiClient Api => CoreSvc.Api;
    public static MessageUnreadService MessageUnread { get; } = new();
    /// <summary>扫码登录接口(不带会话 Cookie, 见 PassportService 的说明)</summary>
    public static PassportService Passport => CoreSvc.Passport;
    public static WebView2Service WebView2 { get; } = new();
    public static PlayerService Player { get; } = new();
    /// <summary>赞助片段标注数据源(SponsorBlock 兼容服务端)</summary>
    public static SponsorBlockService SponsorBlock => CoreSvc.SponsorBlock;
    /// <summary>视频线路(CDN)测速与选择, 设置页可配</summary>
    public static CdnService Cdn => CoreSvc.Cdn;
    public static HistorySyncService HistorySync => CoreSvc.HistorySync;
    public static UserStateBus UserState => CoreSvc.UserState;
    public static NavigationDispatcher? Navigate { get; set; }
}
