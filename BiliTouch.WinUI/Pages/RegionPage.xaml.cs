using System.Threading.Tasks;
using BiliTouch.WinUI.Helpers.Touch;
using Microsoft.UI.Xaml.Controls;

namespace BiliTouch.WinUI.Pages;

public sealed partial class RegionPage : Page
{
    private readonly int _tid;
    private int _page = 1;
    private bool _hasMore = true;
    private bool _loading;
    private int _loadGen;
    private bool _loadedOnce;
    private WinUiModuleGestures? _gestures;

    public RegionPage(int tid, string name)
    {
        InitializeComponent();
        _tid = tid;
        Wall.LoadMoreRequested += () => _ = LoadAsync(reset: false);
        Wall.RetryRequested += () => _ = LoadAsync(reset: true);
        Loaded += (_, _) =>
        {
            if (_gestures == null && Content is Panel p)
                _gestures = WinUiModuleGestures.Install(p, p, () => Wall.InnerScrollViewer, () => LoadAsync(reset: true));
            if (_loadedOnce) return;
            _loadedOnce = true;
            _ = LoadAsync(reset: true);
        };
    }

    private async Task LoadAsync(bool reset)
    {
        if (!reset && (!_hasMore || _loading)) return;
        var myGen = reset ? ++_loadGen : _loadGen;
        _loading = true;
        if (reset) { _page = 1; _hasMore = true; Wall.ShowLoading("正在加载分区推荐…"); }
        else Wall.SetLoadingMore(true);

        try
        {
            var (ok, err, items) = await CoreSvc.Api.GetRegionFeedAsync(_tid, _page);
            if (myGen != _loadGen) return;
            Wall.SetLoadingMore(false);
            if (!ok || items == null || items.Count == 0)
            {
                if (reset) Wall.ShowEmpty(err ?? "加载分区视频失败", showRetry: true);
                else _hasMore = false;
                return;
            }
            _page++;
            if (reset) Wall.SetItems(items);
            else Wall.AppendItems(items);
        }
        finally
        {
            if (myGen == _loadGen) _loading = false;
        }
    }
}
