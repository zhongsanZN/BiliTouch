using System;
using BiliTouch.Models;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace BiliTouch.WinUI.Controls;

/// <summary>
/// 直播间单条实时弹幕卡片控件：
/// - 展示房管/总督/提督/舰长/粉丝勋章彩色徽标、可点击用户名（@回复）与时间戳；
/// - 完整支持普通文字弹幕、内联 [花]/[dog] 表情图片（WinUiCommentText.RenderLiveChat）以及 dm_type=1 大表情/收藏集贴纸；
/// - 右键支持 @回复、复制弹幕、查看主页与一键屏蔽关键词。
/// </summary>
public sealed class LiveChatItemControl : UserControl
{
    public static readonly DependencyProperty EntryProperty = DependencyProperty.Register(
        nameof(Entry),
        typeof(LiveChatEntry),
        typeof(LiveChatItemControl),
        new PropertyMetadata(null, OnEntryChanged));

    public LiveChatEntry? Entry
    {
        get => (LiveChatEntry?)GetValue(EntryProperty);
        set => SetValue(EntryProperty, value);
    }

    public static event Action<LiveChatItemControl, LiveChatEntry>? ReplyRequested;
    public static event Action<LiveChatItemControl, string>? BlockKeywordRequested;

    private readonly Border _rootBorder;
    private readonly Border _badgeBorder;
    private readonly TextBlock _badgeText;
    private readonly Button _userBtn;
    private readonly TextBlock _userText;
    private readonly TextBlock _timeText;
    private readonly WinUiCommentText _richText;
    private readonly Image _stickerImg;
    private readonly TextBlock _stickerCaption;

    public LiveChatItemControl()
    {
        _badgeText = new TextBlock
        {
            FontSize = 10,
            FontWeight = FontWeights.Bold
        };
        _badgeBorder = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1, 5, 1),
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center,
            Child = _badgeText
        };

        _userText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _userBtn = new Button
        {
            Style = Application.Current.Resources["BiliLinkButtonStyle"] as Style,
            Padding = new Thickness(0),
            MinHeight = 0,
            MinWidth = 0,
            VerticalAlignment = VerticalAlignment.Center,
            Content = _userText
        };
        ToolTipService.SetToolTip(_userBtn, "点击 @回复该观众");
        _userBtn.Click += (_, _) =>
        {
            if (Entry is { UserId: > 0 } e && !string.IsNullOrWhiteSpace(e.User))
                ReplyRequested?.Invoke(this, e);
        };

        var leftHeader = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center
        };
        leftHeader.Children.Add(_badgeBorder);
        leftHeader.Children.Add(_userBtn);

        _timeText = new TextBlock
        {
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush
        };
        Grid.SetColumn(_timeText, 1);

        var headerGrid = new Grid { ColumnSpacing = 6 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.Children.Add(leftHeader);
        headerGrid.Children.Add(_timeText);

        _richText = new WinUiCommentText
        {
            TextFontSize = 13,
            TextLineHeight = 19,
            IsSelectable = false
        };

        _stickerImg = new Image
        {
            Height = 62,
            MaxWidth = 136,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 3, 0, 1),
            Visibility = Visibility.Collapsed
        };

        _stickerCaption = new TextBlock
        {
            FontSize = 11,
            Foreground = Application.Current.Resources["BiliTextTertiaryBrush"] as Brush,
            Visibility = Visibility.Collapsed
        };

        var stack = new StackPanel { Spacing = 2 };
        stack.Children.Add(headerGrid);
        stack.Children.Add(_richText);
        stack.Children.Add(_stickerImg);
        stack.Children.Add(_stickerCaption);

        _rootBorder = new Border
        {
            Padding = new Thickness(9, 6, 9, 6),
            CornerRadius = new CornerRadius(8),
            Background = Application.Current.Resources["BiliControlFillDefaultBrush"] as Brush,
            Child = stack
        };

        _rootBorder.ContextFlyout = BuildContextMenu();
        Content = _rootBorder;
    }

    private MenuFlyout BuildContextMenu()
    {
        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            var e = Entry;
            if (e == null) return;

            if (e.UserId > 0 && !string.IsNullOrWhiteSpace(e.User))
            {
                var replyItem = new MenuFlyoutItem { Text = $"@回复 {e.User}", Icon = new FontIcon { Glyph = "\uE97A" } };
                replyItem.Click += (_, _) => ReplyRequested?.Invoke(this, e);
                menu.Items.Add(replyItem);

                var spaceItem = new MenuFlyoutItem { Text = "查看 TA 的主页", Icon = new FontIcon { Glyph = "\uE77B" } };
                spaceItem.Click += (_, _) => AppShell.OpenUserSpace(e.UserId, e.User);
                menu.Items.Add(spaceItem);
            }

            if (!string.IsNullOrWhiteSpace(e.Text))
            {
                var copyItem = new MenuFlyoutItem { Text = "复制弹幕文字", Icon = new FontIcon { Glyph = "\uE8C8" } };
                copyItem.Click += (_, _) =>
                {
                    var dp = new DataPackage();
                    dp.SetText(e.Text);
                    Clipboard.SetContent(dp);
                    AppShell.ShowToast("已复制弹幕");
                };
                menu.Items.Add(copyItem);

                if (e.Kind == LiveChatKind.Danmaku && !e.IsSticker)
                {
                    var blockItem = new MenuFlyoutItem { Text = "屏蔽此弹幕词", Icon = new FontIcon { Glyph = "\uE72E" } };
                    blockItem.Click += (_, _) => BlockKeywordRequested?.Invoke(this, e.Text);
                    menu.Items.Add(blockItem);
                }
            }
        };
        return menu;
    }

    private static void OnEntryChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is LiveChatItemControl ctrl)
            ctrl.Bind(e.NewValue as LiveChatEntry);
    }

    private void Bind(LiveChatEntry? entry)
    {
        if (entry == null)
        {
            _badgeBorder.Visibility = Visibility.Collapsed;
            _userText.Text = "";
            _timeText.Text = "";
            _richText.Visibility = Visibility.Collapsed;
            _stickerImg.Visibility = Visibility.Collapsed;
            _stickerCaption.Visibility = Visibility.Collapsed;
            return;
        }

        // 身份徽章配色（房管/总督/提督/舰长/粉丝勋章区分层次）
        var identity = entry.Identity;
        if (!string.IsNullOrWhiteSpace(identity))
        {
            _badgeBorder.Visibility = Visibility.Visible;
            _badgeText.Text = identity;
            if (entry.IsAdmin)
            {
                _badgeBorder.Background = new SolidColorBrush(Color.FromArgb(0x28, 0xF5, 0x9E, 0x0B));
                _badgeText.Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0xF5, 0x9E, 0x0B));
            }
            else if (entry.GuardLevel is 1 or 2)
            {
                _badgeBorder.Background = new SolidColorBrush(Color.FromArgb(0x28, 0xEC, 0x48, 0x99));
                _badgeText.Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0xEC, 0x48, 0x99));
            }
            else if (entry.GuardLevel == 3)
            {
                _badgeBorder.Background = new SolidColorBrush(Color.FromArgb(0x28, 0x3B, 0x82, 0xF6));
                _badgeText.Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0x3B, 0x82, 0xF6));
            }
            else
            {
                _badgeBorder.Background = Application.Current.Resources["BiliAccentSoftFillBrush"] as Brush;
                _badgeText.Foreground = Application.Current.Resources["BiliAccentTextBrush"] as Brush;
            }
        }
        else
        {
            _badgeBorder.Visibility = Visibility.Collapsed;
        }

        _userText.Text = entry.User;
        _userText.Foreground = entry.IsSelf
            ? (Application.Current.Resources["BiliAccentTextBrush"] as Brush)
            : (Application.Current.Resources["BiliTextSecondaryBrush"] as Brush);
        _timeText.Text = entry.TimeText;

        _rootBorder.Background = entry.Kind == LiveChatKind.System
            ? (Application.Current.Resources["BiliAccentSoftFillBrush"] as Brush)
            : (Application.Current.Resources["BiliControlFillDefaultBrush"] as Brush);

        if (entry.IsSticker)
        {
            _richText.Visibility = !string.IsNullOrWhiteSpace(entry.ReplyUserName) ? Visibility.Visible : Visibility.Collapsed;
            if (!string.IsNullOrWhiteSpace(entry.ReplyUserName))
            {
                _richText.RenderLiveChat(new LiveChatEntry { ReplyUserName = entry.ReplyUserName, Text = "" });
            }

            _stickerImg.Visibility = Visibility.Visible;
            var isGif = entry.EmoticonUrl.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
            WinUiImageCache.SetDecodeWidth(_stickerImg, isGif ? 0 : 180);
            WinUiImageCache.SetUrl(_stickerImg, entry.EmoticonUrl);
            ToolTipService.SetToolTip(_stickerImg, string.IsNullOrWhiteSpace(entry.Text) ? "大表情" : entry.Text);
            _stickerCaption.Visibility = Visibility.Collapsed;
        }
        else
        {
            _stickerImg.Visibility = Visibility.Collapsed;
            _stickerCaption.Visibility = Visibility.Collapsed;
            _richText.Visibility = Visibility.Visible;
            _richText.RenderLiveChat(entry);
        }
    }
}
