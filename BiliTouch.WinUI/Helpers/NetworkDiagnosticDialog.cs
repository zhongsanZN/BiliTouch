using System;
using System.Threading;
using System.Threading.Tasks;
using BiliTouch.Services;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace BiliTouch.WinUI.Helpers;

/// <summary>
/// 统一的网络环境与稿件播放故障排查弹窗（供设置页「网络环境检测」与播放器失败遮罩「排查原因」复用）。
/// 实时流式展示每项检测状态与耗时，结束后输出总体中文结论、可执行建议与一键复制诊断报告。
/// </summary>
public static class NetworkDiagnosticDialog
{
    public static async Task ShowAsync(
        XamlRoot? xamlRoot,
        string? targetBvid = null,
        long targetCid = 0,
        long targetEpId = 0,
        string? targetTitle = null,
        string? lastError = null,
        Action<NetworkDiagnosticReport>? onCompleted = null)
    {
        if (xamlRoot == null) return;

        var dispatcher = DispatcherQueue.GetForCurrentThread();
        var isTargetMode = !string.IsNullOrWhiteSpace(targetBvid) || targetEpId > 0;
        var cts = new CancellationTokenSource();
        NetworkDiagnosticReport? latestReport = null;

        var primaryBrush = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush;
        var secondaryBrush = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush;
        var tertiaryBrush = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush;
        var cardBg = Application.Current.Resources["BiliControlFillDefaultBrush"] as Brush;
        var dividerBrush = Application.Current.Resources["BiliDividerBrush"] as Brush;

        var summaryBanner = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 12, 14, 12),
            Background = cardBg,
            BorderBrush = dividerBrush,
            BorderThickness = new Thickness(1)
        };
        var bannerRow = new Grid { ColumnSpacing = 12 };
        bannerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bannerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var spinner = new ProgressRing { Width = 22, Height = 22, IsActive = true, VerticalAlignment = VerticalAlignment.Center };
        var bannerGlyph = new TextBlock
        {
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 20,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        var iconHost = new Grid { Width = 26, Height = 26, VerticalAlignment = VerticalAlignment.Center };
        iconHost.Children.Add(spinner);
        iconHost.Children.Add(bannerGlyph);
        Grid.SetColumn(iconHost, 0);

        var bannerTitle = new TextBlock
        {
            Text = isTargetMode ? "正在排查播放失败原因…" : "正在检测 B 站网络环境…",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = primaryBrush,
            TextWrapping = TextWrapping.Wrap
        };
        var bannerBody = new TextBlock
        {
            Text = "依次检查本机网卡与系统代理、DNS、主站 API、设备指纹与视频 CDN 节点",
            FontSize = 12,
            Foreground = secondaryBrush,
            TextWrapping = TextWrapping.Wrap
        };
        var bannerTextStack = new StackPanel { Spacing = 3 };
        bannerTextStack.Children.Add(bannerTitle);
        bannerTextStack.Children.Add(bannerBody);
        Grid.SetColumn(bannerTextStack, 1);

        bannerRow.Children.Add(iconHost);
        bannerRow.Children.Add(bannerTextStack);
        summaryBanner.Child = bannerRow;

        var itemsStack = new StackPanel { Spacing = 8 };

        var suggestionsHeader = new TextBlock
        {
            Text = "建议操作",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = primaryBrush,
            Margin = new Thickness(0, 6, 0, 0),
            Visibility = Visibility.Collapsed
        };
        var suggestionsStack = new StackPanel { Spacing = 4, Visibility = Visibility.Collapsed };

        var rootStack = new StackPanel { Spacing = 10, MinWidth = 440 };
        if (!string.IsNullOrWhiteSpace(lastError))
        {
            var errNote = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 8, 12, 8),
                Background = new SolidColorBrush(Color.FromArgb(26, 0xE8, 0x45, 0x45)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(80, 0xE8, 0x45, 0x45)),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = $"触发错误：{lastError}",
                    FontSize = 12,
                    Foreground = primaryBrush,
                    TextWrapping = TextWrapping.Wrap
                }
            };
            rootStack.Children.Add(errNote);
        }

        rootStack.Children.Add(summaryBanner);
        var coverSlot = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        if (CoreHost.VideoCovers is { } covers)
        {
            rootStack.Children.Add(coverSlot);
            var copy = new Button { Content = "复制封面记录", HorizontalAlignment = HorizontalAlignment.Right };
            copy.Click += (_, _) =>
            {
                var item = covers.Snapshot(8);
                coverSlot.Content = BuildCheckCard(covers.Snapshot());
                var data = new DataPackage();
                data.SetText($"BiliTouch {App.VersionText} · {Environment.OSVersion} · {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n" +
                    $"{item.Name} · {item.Summary}\n{item.Detail}");
                Clipboard.SetContent(data);
                AppShell.ShowToast("已复制封面记录");
            };
            rootStack.Children.Add(copy);
        }
        rootStack.Children.Add(itemsStack);
        rootStack.Children.Add(suggestionsHeader);
        rootStack.Children.Add(suggestionsStack);

        var scroll = new ScrollViewer
        {
            MaxHeight = 420,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = rootStack
        };

        var dlg = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = isTargetMode ? "播放故障排查" : "网络环境检测",
            Content = scroll,
            PrimaryButtonText = "复制诊断报告",
            SecondaryButtonText = "重新检测",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false,
            IsSecondaryButtonEnabled = false
        };

        Border BuildCheckCard(DiagnosticCheckItem item)
        {
            var (glyph, tintColor) = item.Status switch
            {
                DiagnosticStatus.Pass => ("\uE73E", Color.FromArgb(255, 0x2E, 0xA0, 0x43)),
                DiagnosticStatus.Warn => ("\uE7BA", Color.FromArgb(255, 0xD9, 0x82, 0x2B)),
                DiagnosticStatus.Fail => ("\uE711", Color.FromArgb(255, 0xE5, 0x48, 0x4D)),
                _ => ("\uE946", Color.FromArgb(255, 0x00, 0x8A, 0xC5))
            };
            var tintBrush = new SolidColorBrush(tintColor);

            var grid = new Grid { ColumnSpacing = 10 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var badge = new Border
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(12),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 1, 0, 0),
                Background = new SolidColorBrush(Color.FromArgb(34, tintColor.R, tintColor.G, tintColor.B)),
                Child = new TextBlock
                {
                    Text = glyph,
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                    FontSize = 11.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = tintBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Grid.SetColumn(badge, 0);

            var textCol = new StackPanel { Spacing = 2 };
            textCol.Children.Add(new TextBlock
            {
                Text = item.Name,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = primaryBrush
            });
            textCol.Children.Add(new TextBlock
            {
                Text = item.Summary,
                FontSize = 12,
                Foreground = secondaryBrush,
                TextWrapping = TextWrapping.Wrap
            });
            if (!string.IsNullOrWhiteSpace(item.Detail))
            {
                textCol.Children.Add(new TextBlock
                {
                    Text = item.Key == "covers" ? item.Detail.Split('\n')[0].TrimEnd() : item.Detail,
                    FontSize = 11,
                    Foreground = tertiaryBrush,
                    TextWrapping = TextWrapping.Wrap
                });
            }
            Grid.SetColumn(textCol, 1);

            grid.Children.Add(badge);
            grid.Children.Add(textCol);

            if (item.LatencyMs >= 0)
            {
                var latency = new TextBlock
                {
                    Text = $"{item.LatencyMs} ms",
                    FontSize = 11.5,
                    Foreground = tertiaryBrush,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(4, 2, 0, 0)
                };
                Grid.SetColumn(latency, 2);
                grid.Children.Add(latency);
            }

            return new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 9, 12, 9),
                Background = cardBg,
                BorderBrush = dividerBrush,
                BorderThickness = new Thickness(1),
                Child = grid
            };
        }

        async Task ExecuteRunAsync()
        {
            cts.Cancel();
            cts.Dispose();
            cts = new CancellationTokenSource();
            var token = cts.Token;

            latestReport = null;
            dlg.IsPrimaryButtonEnabled = false;
            dlg.IsSecondaryButtonEnabled = false;
            itemsStack.Children.Clear();
            if (CoreHost.VideoCovers is { } log) coverSlot.Content = BuildCheckCard(log.Snapshot());
            suggestionsStack.Children.Clear();
            suggestionsHeader.Visibility = Visibility.Collapsed;
            suggestionsStack.Visibility = Visibility.Collapsed;
            spinner.IsActive = true;
            spinner.Visibility = Visibility.Visible;
            bannerGlyph.Visibility = Visibility.Collapsed;
            bannerTitle.Text = isTargetMode ? "正在排查播放失败原因…" : "正在检测 B 站网络环境…";
            bannerBody.Text = "依次检查本机网卡与系统代理、DNS、主站 API、设备指纹、封面图床与视频 CDN 节点";
            summaryBanner.BorderBrush = dividerBrush;

            try
            {
                var report = await NetworkDiagnosticService.RunAsync(
                    CoreSvc.Api,
                    CoreSvc.Settings,
                    targetBvid: targetBvid,
                    targetCid: targetCid,
                    targetEpId: targetEpId,
                    targetTitle: targetTitle,
                    lastError: lastError,
                    onItemCompleted: item =>
                    {
                        if (token.IsCancellationRequested) return;
                        dispatcher?.TryEnqueue(() =>
                        {
                            if (token.IsCancellationRequested) return;
                            if (item.Key == "covers") coverSlot.Content = BuildCheckCard(item);
                            else itemsStack.Children.Add(BuildCheckCard(item));
                        });
                    },
                    ct: token);

                if (token.IsCancellationRequested) return;
                latestReport = report;
                spinner.IsActive = false;
                spinner.Visibility = Visibility.Collapsed;
                bannerGlyph.Visibility = Visibility.Visible;

                var hasFail = false;
                var hasWarn = false;
                foreach (var c in report.Checks)
                {
                    if (c.Status == DiagnosticStatus.Fail) hasFail = true;
                    else if (c.Status == DiagnosticStatus.Warn) hasWarn = true;
                }

                var accentColor = hasFail
                    ? Color.FromArgb(255, 0xE5, 0x48, 0x4D)
                    : hasWarn
                        ? Color.FromArgb(255, 0xD9, 0x82, 0x2B)
                        : Color.FromArgb(255, 0x2E, 0xA0, 0x43);
                bannerGlyph.Text = hasFail ? "\uE783" : hasWarn ? "\uE7BA" : "\uE73E";
                bannerGlyph.Foreground = new SolidColorBrush(accentColor);
                summaryBanner.BorderBrush = new SolidColorBrush(Color.FromArgb(140, accentColor.R, accentColor.G, accentColor.B));
                bannerTitle.Text = report.OverallTitle;
                bannerBody.Text = report.OverallConclusion;

                if (report.Suggestions.Count > 0)
                {
                    suggestionsHeader.Visibility = Visibility.Visible;
                    suggestionsStack.Visibility = Visibility.Visible;
                    for (var i = 0; i < report.Suggestions.Count; i++)
                    {
                        suggestionsStack.Children.Add(new TextBlock
                        {
                            Text = $"{i + 1}. {report.Suggestions[i]}",
                            FontSize = 12,
                            Foreground = secondaryBrush,
                            TextWrapping = TextWrapping.Wrap
                        });
                    }
                }

                dlg.IsPrimaryButtonEnabled = true;
                dlg.IsSecondaryButtonEnabled = true;
                onCompleted?.Invoke(report);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                spinner.IsActive = false;
                spinner.Visibility = Visibility.Collapsed;
                bannerGlyph.Visibility = Visibility.Visible;
                bannerGlyph.Text = "\uE783";
                bannerGlyph.Foreground = new SolidColorBrush(Color.FromArgb(255, 0xE5, 0x48, 0x4D));
                bannerTitle.Text = "检测过程中发生异常";
                bannerBody.Text = ex.Message;
                dlg.IsSecondaryButtonEnabled = true;
            }
        }

        dlg.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true; // 复制后保留弹窗方便继续查看
            if (latestReport == null) return;
            var ver = App.VersionText;
            var dp = new DataPackage();
            dp.SetText(latestReport.ToPlainTextReport(ver));
            Clipboard.SetContent(dp);
            AppShell.ShowToast("已复制网络诊断报告到剪贴板");
        };

        dlg.SecondaryButtonClick += (s, args) =>
        {
            args.Cancel = true;
            _ = ExecuteRunAsync();
        };

        dlg.Opened += (s, e) => { _ = ExecuteRunAsync(); };
        dlg.Closed += (_, _) =>
        {
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        };

        await WinUiDialogService.ShowAsync(dlg, xamlRoot);
    }
}
