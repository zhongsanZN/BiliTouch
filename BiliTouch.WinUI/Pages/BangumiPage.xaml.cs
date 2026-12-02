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
            var (ok, err, detail) = await CoreSvc.Api.GetBangumiDetailAsync(_seasonId);
            if (!ok || detail == null)
            {
                AppShell.ShowToast(err ?? "加载番剧详情失败");
                return;
            }

            _detail = detail;
            DetailCard.Visibility = Visibility.Visible;
            TitleText.Text = detail.Title;
            ScoreText.Text = detail.ScoreText;
            MetaText.Text = string.Join(" · ", new[] { detail.SeasonTypeName, detail.Area, detail.Styles }.Where(s => !string.IsNullOrWhiteSpace(s)));
            RenewalText.Text = detail.Renewal;
            DescText.Text = detail.Evaluate;
            WinUiImageCache.SetDecodeWidth(PosterImg, 360);
            WinUiImageCache.SetUrl(PosterImg, detail.Cover);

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
                    btn.Click += (_, _) => AppShell.OpenBvid(e.Bvid, $"{detail.Title} {e.DisplayTitle}", e.Cid, e.EpId);
                    buttons.Add(btn);
                }
                EpisodesRepeater.ItemsSource = buttons;
            }
        }
        finally
        {
            LoadingRing.IsActive = false;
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
