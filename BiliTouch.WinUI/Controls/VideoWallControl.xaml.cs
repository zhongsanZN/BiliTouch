using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using BiliTouch.Models;
using BiliTouch.Services;
using BiliTouch.WinUI.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BiliTouch.WinUI.Controls;

/// <summary>
/// 1:1 复刻原版 WPF CardWall + VirtualizingCardWallPanel 的虚拟化自适应多列视频卡片墙：
/// 精确同步 Gap=16 / MinItemWidth=220 / Dead=24 迟滞 / TabletPortrait 2-3 列 / 封面 16:9 高度实时下发，
/// 彻底消除行间裁切与列数偏差，同时保持 500+ 卡片 120Hz 虚拟化流畅度。
/// </summary>
public sealed partial class VideoWallControl : UserControl
{

    private readonly List<VideoItem> _rawItems = new();
    private readonly HashSet<VideoCardControl> _realizedCards = new();
    // 全量替换只通知一次。分页仍逐项追加，避免重置滚动锚点。
    private sealed class WallItems : ObservableCollection<VideoItem>
    {
        internal void Replace(List<VideoItem> all)
        {
            CheckReentrancy();
            var filter = CoreFilterService.Instance;
            Items.Clear();
            foreach (var item in all)
                if (filter.Matches(item)) Items.Add(item);
            OnPropertyChanged(new(nameof(Count)));
            OnPropertyChanged(new("Item[]"));
            OnCollectionChanged(new(System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
        }
    }

    private readonly WallItems _visible = new();
    public ObservableCollection<VideoItem> VisibleItems => _visible;

    public string ExtraActionLabel { get; set; } = "";
    public bool ShowBackToTop { get; set; } = true;
    public Thickness ContentPadding
    {
        get => InnerStack.Padding;
        set
        {
            InnerStack.Padding = value;
            UpdateGridColumns(Scroller.ActualWidth);
        }
    }

    public double VerticalOffset => Scroller.VerticalOffset;
    public ScrollViewer InnerScrollViewer => Scroller;

    public event Action<VideoItem>? ExtraActionClicked;
    public event Action? LoadMoreRequested;
    public event Action? RetryRequested;
    public event Action<double>? ScrollOffsetChanged;

    private bool _loadingMore;
    internal bool IsBusy => _loadingMore || CenterRing.IsActive;
    private double _slotWidth;
    private int _currentColumns;
    private double _currentCoverHeight = 132.0;
    private Action? _errorBannerAction;

    public VideoWallControl()
    {
        InitializeComponent();
        Repeater.ItemsSource = VisibleItems;
        Repeater.ElementPrepared += OnElementPrepared;
        Repeater.ElementClearing += OnElementClearing;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        CoreFilterService.Instance.Changed -= OnFilterChanged;
        CoreFilterService.Instance.Changed += OnFilterChanged;
        CoreSvc.Settings.LayoutChanged -= OnLayoutSettingsChanged;
        CoreSvc.Settings.LayoutChanged += OnLayoutSettingsChanged;
        UpdateGridColumns(Scroller.ActualWidth);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        CoreFilterService.Instance.Changed -= OnFilterChanged;
        CoreSvc.Settings.LayoutChanged -= OnLayoutSettingsChanged;
    }

    private void OnLayoutSettingsChanged() =>
        DispatcherQueue.TryEnqueue(() => UpdateGridColumns(Scroller.ActualWidth));

    private void OnElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is VideoCardControl card)
        {
            _realizedCards.Add(card);
            card.CoverHeight = _currentCoverHeight;
            card.ExtraActionLabel = ExtraActionLabel;
            card.ExtraActionClicked -= OnCardExtraAction;
            card.ExtraActionClicked += OnCardExtraAction;
        }
    }

    private void OnElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is VideoCardControl card)
        {
            _realizedCards.Remove(card);
            card.ExtraActionClicked -= OnCardExtraAction;
            card.Recycle();
        }
    }

    private void OnCardExtraAction(VideoItem item) => ExtraActionClicked?.Invoke(item);

    public void SetItems(IEnumerable<VideoItem> items)
    {
        _rawItems.Clear();
        _rawItems.AddRange(items);
        HideErrorBanner();
        _visible.Replace(_rawItems);
        UpdateFilterState();
    }

    public void AppendItems(IEnumerable<VideoItem> items)
    {
        var filter = CoreFilterService.Instance;
        foreach (var item in items)
        {
            _rawItems.Add(item);
            if (filter.Matches(item))
                VisibleItems.Add(item);
        }
        UpdateFilterState();
    }

    private void UpdateFilterState()
    {
        if (VisibleItems.Count > 0) HideCenterState();
        else if (_rawItems.Count > 0) ShowEmpty("本页内容已全部过滤", showRetry: true);
        else ShowEmpty();
    }

    public void RemoveItem(VideoItem item)
    {
        _rawItems.Remove(item);
        VisibleItems.Remove(item);
    }

    public void Clear()
    {
        HideCenterState();
        HideErrorBanner();
        SetLoadingMore(false);
        _rawItems.Clear();
        VisibleItems.Clear();
    }

    public void ShowLoading(string message = "加载中…")
    {
        HideErrorBanner();
        SetLoadingMore(false);
        CenterStatePanel.Visibility = Visibility.Visible;
        CenterRing.IsActive = true;
        CenterRing.Visibility = Visibility.Visible;
        CenterMessage.Text = message;
        CenterRetryBtn.Visibility = Visibility.Collapsed;
    }

    public void ShowEmpty(string message = "暂无内容", bool showRetry = false)
    {
        CenterStatePanel.Visibility = Visibility.Visible;
        CenterRing.IsActive = false;
        CenterRing.Visibility = Visibility.Collapsed;
        CenterMessage.Text = message;
        CenterRetryBtn.Visibility = showRetry ? Visibility.Visible : Visibility.Collapsed;
    }

    public void ShowErrorBanner(string message, string actionText = "重试", bool accentAction = false, Action? onAction = null)
    {
        HideCenterState();
        ErrorBannerText.Text = message;
        ErrorBannerBtn.Content = actionText;
        ErrorBannerBtn.Style = Application.Current.Resources[accentAction ? "BiliAccentButtonStyle" : "BiliSubtleButtonStyle"] as Style;
        _errorBannerAction = onAction;
        ErrorBanner.Visibility = Visibility.Visible;
    }

    public void HideErrorBanner()
    {
        ErrorBanner.Visibility = Visibility.Collapsed;
        _errorBannerAction = null;
    }

    public void HideCenterState()
    {
        CenterStatePanel.Visibility = Visibility.Collapsed;
        CenterRing.IsActive = false;
    }

    public void SetLoadingMore(bool loading, string? text = null)
    {
        _loadingMore = loading;
        LoadMoreFooter.Visibility = loading || !string.IsNullOrEmpty(text) ? Visibility.Visible : Visibility.Collapsed;
        LoadMoreRing.IsActive = loading;
        LoadMoreRing.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        LoadMoreText.Text = text ?? "加载中…";
    }

    public void ScrollToTop() => Scroller.ChangeView(null, 0, null);

    public void RefreshLayoutMetrics() => UpdateGridColumns(Scroller.ActualWidth);

    private void OnFilterChanged()
    {
        _visible.Replace(_rawItems);
        if (_rawItems.Count > 0) UpdateFilterState();
    }

    private void OnScrollerSizeChanged(object sender, SizeChangedEventArgs e) => UpdateGridColumns(e.NewSize.Width);

    private void UpdateGridColumns(double viewportWidth)
    {
        if (viewportWidth < 120) return;

        var pad = InnerStack.Padding;
        var avail = Math.Max(180.0, viewportWidth - pad.Left - pad.Right);
        var posture = WinUiResponsive.CurrentPosture;
        var (cols, slotW, _, coverH) = WinUiCardWall.Compute(avail, _currentColumns, posture, 16.0 / 9.0);
        if (_currentColumns == cols && _slotWidth == slotW && _currentCoverHeight == coverH) return;
        _slotWidth = slotW;
        _currentColumns = cols;
        _currentCoverHeight = coverH;

        var slotH = coverH + VideoCardControl.NonCoverHeight;

        WallLayout.MinColumnSpacing = 0;
        WallLayout.MinRowSpacing = 0;
        WallLayout.MaximumRowsOrColumns = cols;
        WallLayout.MinItemWidth = slotW;
        WallLayout.MinItemHeight = slotH;

        foreach (var card in _realizedCards)
            card.CoverHeight = coverH;
    }

    private void OnScrollViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        var offset = Scroller.VerticalOffset;
        var visibility = ShowBackToTop && offset > 400 ? Visibility.Visible : Visibility.Collapsed;
        if (BackToTopBtn.Visibility != visibility) BackToTopBtn.Visibility = visibility;

        ScrollOffsetChanged?.Invoke(offset);

        if (!IsBusy && Scroller.ScrollableHeight > 80 && offset >= Scroller.ScrollableHeight - 240)
        {
            LoadMoreRequested?.Invoke();
        }
    }

    private void OnBackToTopClick(object sender, RoutedEventArgs e) => ScrollToTop();
    private void OnRetryClick(object sender, RoutedEventArgs e) => RetryRequested?.Invoke();

    private void OnErrorBannerActionClick(object sender, RoutedEventArgs e)
    {
        if (_errorBannerAction != null) _errorBannerAction();
        else RetryRequested?.Invoke();
    }
}
