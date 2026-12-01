using BiliTouch.Services;

namespace BiliTouch;

/// <summary>
/// UI 框架无关的共享核心服务容器。
/// WPF 宿主（<c>Svc</c>）与 WinUI 3 宿主共同转发到此处的同一批单例，保证架构单一真理源。
/// </summary>
public static class CoreSvc
{
    public static SettingsStore Settings => SettingsStore.Instance;
    public static SessionManager Session => SessionManager.Instance;
    public static SearchHistoryService SearchHistory => SearchHistoryService.Instance;
    public static DownloadProgressService DownloadProgress => DownloadProgressService.Instance;
    public static ApiClient Api { get; } = new();
    public static PassportService Passport => PassportService.Instance;
    public static SponsorBlockService SponsorBlock => SponsorBlockService.Instance;
    public static CdnService Cdn => CdnService.Instance;
    public static HistorySyncService HistorySync => HistorySyncService.Instance;
    public static UserStateBus UserState => UserStateBus.Instance;
}
