using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BiliTouch.WinUI.Pages;

public sealed partial class BangumiPage : Page
{
    private readonly long _seasonId;
    private readonly long _epId;
    private BangumiDetail? _detail;
    private bool _loadedOnce;

    public BangumiPage(long seasonId, long epId = 0)
    {
        InitializeComponent();
        _seasonId = seasonId;
        _epId = epId;
        BiliTouch.WinUI.Helpers.Touch.WinUiQuickCopyHelper.Attach(
            DescHost,
            () => _detail?.Evaluate?.Trim(),
            label: "番剧简介");
        Loaded += (_, _) =>
        {
            if (_loadedOnce) return;
            _loadedOnce = true;
            _ = LoadAsync();
        };
    }

    private async Task LoadAsync()
    {
        LoadingRing.IsActive = true;
        try
        {
            var (ok, err, detail) = await CoreSvc.Api.GetBangumiDetailAsync(_seasonId, _epId);
            if (!ok || detail == null)
            {
                AppShell.ShowToast(err ?? "加载番剧详情失败");
                return;
            }

            _detail = detail;
            _isFollowed = detail.IsFollowed;
            DetailCard.Visibility = Visibility.Visible;
            TitleText.Text = detail.Title;
            ScoreText.Text = detail.ScoreText;
            MetaText.Text = string.Join(" · ", new[] { detail.SeasonTypeName, detail.Area, detail.Styles }.Where(s => !string.IsNullOrWhiteSpace(s)));
            RenewalText.Text = detail.Renewal;
            DescText.TextForeground = Application.Current.Resources["BiliTextSecondaryBrush"] as Microsoft.UI.Xaml.Media.Brush;
            DescText.RenderRichText(detail.Evaluate);
            WinUiImageCache.SetDecodeWidth(PosterImg, 360);
            WinUiImageCache.SetUrl(PosterImg, detail.Cover);
            UpdateFollowButtonUi();

            // 同系列多季切换
            SeasonsRow.Children.Clear();
            if (detail.Seasons.Count > 1)
            {
                SeasonsSection.Visibility = Visibility.Visible;
                foreach (var s in detail.Seasons)
                {
                    var sRef = s;
                    var isCurrent = sRef.SeasonId == detail.SeasonId;
                    var sBtn = new Button
                    {
                        Content = string.IsNullOrWhiteSpace(sRef.Badge) ? sRef.SeasonTitle : $"{sRef.SeasonTitle} · {sRef.Badge}",
                        Style = Application.Current.Resources[isCurrent ? "BiliAccentButtonStyle" : "BiliSubtleButtonStyle"] as Style,
                        Padding = new Thickness(14, 7, 14, 7)
                    };
                    if (!isCurrent)
                        sBtn.Click += (_, _) => AppShell.OpenBangumi(sRef.SeasonId);
                    SeasonsRow.Children.Add(sBtn);
                }
            }
            else
            {
                SeasonsSection.Visibility = Visibility.Collapsed;
            }

            if (detail.Episodes.Count > 0)
            {
                EpisodesSection.Visibility = Visibility.Visible;
                EpisodesHeader.Text = $"正片选集（共 {detail.Episodes.Count} 话）";
                var buttons = new List<Button>();
                foreach (var ep in detail.Episodes)
                {
                    var e = ep;
                    var btn = new Button
                    {
                        Content = new TextBlock { Text = e.DisplayTitle, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13 },
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Left,
                        Style = Application.Current.Resources[_epId > 0 && e.EpId == _epId ? "BiliAccentButtonStyle" : "BiliSubtleButtonStyle"] as Style,
                        IsEnabled = !string.IsNullOrWhiteSpace(e.Bvid) || (e.EpId > 0 && e.Cid > 0)
                    };
                    System.Func<bool>? suppressPress=null;
                    btn.Click += (_, _) => { if (suppressPress?.Invoke()!=true) AppShell.OpenBvid(e.Bvid, $"{detail.Title} {e.DisplayTitle}", e.Cid, e.EpId); };
                    if (!string.IsNullOrWhiteSpace(e.Bvid))
                    {
                        var epVideo = new VideoItem
                        {
                            Bvid = e.Bvid,
                            Title = $"{detail.Title} {e.DisplayTitle}",
                            Cover = !string.IsNullOrWhiteSpace(e.Cover) ? e.Cover : detail.Cover
                        };
                        suppressPress=BiliTouch.WinUI.Helpers.VideoCardContextMenuHelper.Attach(
                            btn,
                            () => epVideo,
                            new BiliTouch.WinUI.Helpers.VideoCardMenuOptions
                            {
                                PlayLabel = "播放此集",
                                OnPlay = _ => AppShell.OpenBvid(e.Bvid, epVideo.Title, e.Cid, e.EpId),
                                HideBlockActions = true
                            });
                    }
                    buttons.Add(btn);
                }
                EpisodesRepeater.ItemsSource = buttons;
            }

            // 预告 / PV / 花絮分区
            ExtraSectionsPanel.Children.Clear();
            if (detail.Sections.Count > 0)
            {
                ExtraSectionsPanel.Visibility = Visibility.Visible;
                foreach (var sec in detail.Sections)
                {
                    var secBox = new StackPanel { Spacing = 8 };
                    secBox.Children.Add(new TextBlock
                    {
                        Text = $"{sec.Title}（{sec.Episodes.Count}）",
                        Style = Application.Current.Resources["BiliSectionTitleStyle"] as Style
                    });
                    var rep = new ItemsRepeater
                    {
                        Layout = new UniformGridLayout
                        {
                            MinItemWidth = 210,
                            MinItemHeight = 46,
                            MinColumnSpacing = 10,
                            MinRowSpacing = 10,
                            ItemsStretch = UniformGridLayoutItemsStretch.Fill
                        }
                    };
                    var secBtns = new List<Button>();
                    foreach (var ep in sec.Episodes)
                    {
                        var e = ep;
                        var btn = new Button
                        {
                            Content = new TextBlock { Text = e.DisplayTitle, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12.5 },
                            HorizontalAlignment = HorizontalAlignment.Stretch,
                            HorizontalContentAlignment = HorizontalAlignment.Left,
                            Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style
                        };
                        System.Func<bool>? suppressPress=null;
                        btn.Click += (_, _) => { if (suppressPress?.Invoke()!=true) AppShell.OpenBvid(e.Bvid, $"{detail.Title} {e.DisplayTitle}", e.Cid, e.EpId); };
                        if (!string.IsNullOrWhiteSpace(e.Bvid))
                        {
                            var epVideo = new VideoItem
                            {
                                Bvid = e.Bvid,
                                Title = $"{detail.Title} {e.DisplayTitle}",
                                Cover = !string.IsNullOrWhiteSpace(e.Cover) ? e.Cover : detail.Cover
                            };
                            suppressPress=BiliTouch.WinUI.Helpers.VideoCardContextMenuHelper.Attach(
                                btn,
                                () => epVideo,
                                new BiliTouch.WinUI.Helpers.VideoCardMenuOptions
                                {
                                    PlayLabel = "播放此集",
                                    OnPlay = _ => AppShell.OpenBvid(e.Bvid, epVideo.Title, e.Cid, e.EpId),
                                    HideBlockActions = true
                                });
                        }
                        secBtns.Add(btn);
                    }
                    rep.ItemsSource = secBtns;
                    secBox.Children.Add(rep);
                    ExtraSectionsPanel.Children.Add(secBox);
                }
            }
            else
            {
                ExtraSectionsPanel.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            LoadingRing.IsActive = false;
        }
    }

    private bool _isFollowed;
    private bool _followBusy;

    private void UpdateFollowButtonUi()
    {
        var isCinema = _detail?.SeasonTypeName is "电影" or "纪录片" or "电视剧" or "综艺";
        BtnFollowBangumi.Content = _isFollowed ? (isCinema ? "✓ 已追剧" : "✓ 已追番") : (isCinema ? "+ 追剧" : "+ 追番");
        BtnFollowBangumi.Style = Application.Current.Resources[_isFollowed ? "BiliSubtleButtonStyle" : "BiliAccentButtonStyle"] as Style;
    }

    private async void OnToggleFollowClick(object sender, RoutedEventArgs e)
    {
        if (_followBusy || _seasonId <= 0) return;
        if (!CoreSvc.Session.HasLogin)
        {
            AppShell.ShowToast("请先登录后再追番");
            return;
        }
        _followBusy = true;
        BtnFollowBangumi.IsEnabled = false;
        var next = !_isFollowed;
        try
        {
            var res = await CoreSvc.Api.FollowBangumiAsync(_seasonId, next);
            if (res.ok)
            {
                _isFollowed = next;
                UpdateFollowButtonUi();
                AppShell.ShowToast(next ? "追番成功" : "已取消追番");
            }
            else
            {
                AppShell.ShowToast($"操作失败：{res.err}");
            }
        }
        catch (System.Exception ex)
        {
            CoreHost.ReportError(ex);
            AppShell.ShowToast($"操作失败：{ex.Message}");
        }
        finally
        {
            _followBusy = false;
            BtnFollowBangumi.IsEnabled = true;
        }
    }

    private void OnPlayFirstClick(object sender, RoutedEventArgs e)
    {
        var ep = (_epId > 0 ? _detail?.Episodes.FirstOrDefault(x => x.EpId == _epId && (!string.IsNullOrWhiteSpace(x.Bvid) || (x.EpId > 0 && x.Cid > 0))) : null)
            ?? _detail?.Episodes.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.Bvid) || (x.EpId > 0 && x.Cid > 0));
        if (ep != null && _detail != null)
            AppShell.OpenBvid(ep.Bvid, $"{_detail.Title} {ep.DisplayTitle}", ep.Cid, ep.EpId);
    }
}
