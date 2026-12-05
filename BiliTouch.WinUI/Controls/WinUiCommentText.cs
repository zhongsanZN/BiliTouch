using System;
using System.Collections.Generic;
using System.Text;
using BiliTouch.Helpers;
using BiliTouch.Models;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Helpers.Touch;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace BiliTouch.WinUI.Controls;

/// <summary>
/// 1:1 复刻原版 WPF Views/Controls/CommentText.cs + DynamicRichText.cs，并增强全站蓝链路由：
/// 基于 RichTextBlock 支持文本拖选复制、@提及可点击蓝链、URL/b23/BV/av/cv/ep/ss 可点击蓝链、
/// 小黄脸内联图片、收藏集/联动大表情（size>=2 放大渲染）、动态 GIF 表情原生播放、
/// 视频时间锚点空降以及动态话题/链接可点击节点。
/// </summary>
public sealed class WinUiCommentText : UserControl
{
    private static readonly SolidColorBrush LightLinkBrush = new(Color.FromArgb(255, 0x00, 0x8A, 0xC5));
    private static readonly SolidColorBrush DarkLinkBrush = new(Color.FromArgb(255, 0x4D, 0xB8, 0xE8));
    private static long _lastHyperlinkClickTick;

    /// <summary>刚触发过内联蓝链点击（220ms 窗口），外层容器（如楼中楼预览框）应跳过本次冒泡 Tapped。</summary>
    public static bool ShouldSuppressParentTap => Environment.TickCount64 < _lastHyperlinkClickTick + 220;

    private static void MarkHyperlinkClicked() => _lastHyperlinkClickTick = Environment.TickCount64;

    private readonly RichTextBlock _rtb;
    private readonly MenuFlyout _defaultContextFlyout;

    public event Action<DynamicRichNode>? DynamicNodeActivated;
    public event Action<double>? TimestampClicked;
    public bool EnableTimestamps { get; set; }
    public bool EnableLinks { get; set; } = true;
    public bool EnableMentions { get; set; } = true;

    public string PlainText => _rawPlainText;

    public double TextFontSize
    {
        get => _rtb.FontSize;
        set => _rtb.FontSize = value;
    }

    public double TextLineHeight
    {
        get => _rtb.LineHeight;
        set => _rtb.LineHeight = value;
    }

    public Brush? TextForeground
    {
        get => _rtb.Foreground;
        set => _rtb.Foreground = value;
    }

    public bool IsSelectable
    {
        get => _rtb.IsTextSelectionEnabled;
        set => _rtb.IsTextSelectionEnabled = value;
    }

    public int TextMaxLines
    {
        get => _rtb.MaxLines;
        set
        {
            _rtb.MaxLines = value;
            _rtb.TextTrimming = value > 0 ? TextTrimming.CharacterEllipsis : TextTrimming.None;
        }
    }

    /// <summary>当外层容器挂载了 <see cref="WinUiQuickCopyHelper"/> 时隐藏默认右键菜单，避免重复弹窗。</summary>
    public bool SuppressDefaultContextMenu
    {
        get => _rtb.ContextFlyout == null;
        set => _rtb.ContextFlyout = value ? null : _defaultContextFlyout;
    }

    private string _rawPlainText = "";

    public WinUiCommentText()
    {
        _rtb = new RichTextBlock
        {
            FontSize = 14,
            LineHeight = 22,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            Foreground = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush
        };

        _defaultContextFlyout = new MenuFlyout();
        var copyItem = new MenuFlyoutItem { Text = "复制文字", Icon = new FontIcon { Glyph = "\uE8C8" } };
        copyItem.Click += (_, _) =>
        {
            var txt = !string.IsNullOrEmpty(_rtb.SelectedText) ? _rtb.SelectedText : _rawPlainText;
            if (string.IsNullOrEmpty(txt)) return;
            var dp = new DataPackage();
            dp.SetText(txt);
            Clipboard.SetContent(dp);
            AppShell.ShowToast("已复制文字");
        };
        _defaultContextFlyout.Items.Add(copyItem);
        _rtb.ContextFlyout = _defaultContextFlyout;

        Content = _rtb;
    }

    private Brush ResolveLinkBrush()
    {
        var dark = ActualTheme == ElementTheme.Dark
            || (ActualTheme == ElementTheme.Default && Application.Current.RequestedTheme == ApplicationTheme.Dark);
        return dark ? DarkLinkBrush : LightLinkBrush;
    }

    private Hyperlink CreateBlueLink(string displayText, Action onClick, bool semiBold = false, string? tooltip = null)
    {
        var link = new Hyperlink
        {
            UnderlineStyle = UnderlineStyle.None,
            Foreground = ResolveLinkBrush()
        };
        var run = new Run { Text = displayText };
        if (semiBold) run.FontWeight = FontWeights.SemiBold;
        link.Inlines.Add(run);
        _ = tooltip;
        link.Click += (_, _) =>
        {
            if (WinUiHorizontalSwipe.ShouldSuppressTap) return;
            MarkHyperlinkClicked();
            onClick();
        };
        return link;
    }

    /// <summary>渲染纯文本简介/签名/公告（自动将 @提及、URL、b23、BV/av/cv/ep/ss 与可选时间锚点转为可点击蓝链）。</summary>
    public void RenderRichText(string? text, bool enableTimestamps = false)
    {
        _rtb.Blocks.Clear();
        var p = new Paragraph();
        _rtb.Blocks.Add(p);

        var raw = text ?? "";
        _rawPlainText = raw;
        if (raw.Length == 0) return;

        AppendTokenizedText(p, raw, mentionMids: null, parseTimestamps: enableTimestamps);
    }

    /// <summary>渲染评论正文（支持前缀、可点击 @提及蓝链、链接/BV蓝链、小表情与收藏集大表情图片、GIF 动图表情）。</summary>
    public void RenderComment(CommentItem? item, string? prefix = null, Brush? prefixForeground = null)
    {
        _rtb.Blocks.Clear();
        var p = new Paragraph();
        _rtb.Blocks.Add(p);

        var text = item?.Content ?? "";
        _rawPlainText = text;

        var tertiary = prefixForeground ?? (Application.Current.Resources["BiliTextTertiaryBrush"] as Brush);
        if (!string.IsNullOrEmpty(prefix))
        {
            p.Inlines.Add(new Run
            {
                Text = prefix,
                FontWeight = FontWeights.SemiBold,
                Foreground = tertiary
            });
        }

        AppendCommentBody(p, item, text);
    }

    /// <summary>
    /// 渲染楼中楼预览回复：使用真实粉色圆角 UP 图标徽章（替代纯文本 [UP]），
    /// 并支持 UP主赞 徽标、可点击作者/@提及/链接蓝链与表情渲染。
    /// </summary>
    public void RenderPreviewReply(CommentItem? sub, Brush? authorForeground = null)
    {
        _rtb.Blocks.Clear();
        var p = new Paragraph();
        _rtb.Blocks.Add(p);

        if (sub == null)
        {
            _rawPlainText = "";
            return;
        }

        var text = sub.Content ?? "";
        _rawPlainText = text;
        var authorBrush = authorForeground ?? (Application.Current.Resources["BiliTextSecondaryBrush"] as Brush);

        if (!string.IsNullOrEmpty(sub.UserName))
        {
            if (sub.Mid > 0)
            {
                var uid = sub.Mid;
                var uname = sub.UserName;
                var authorLink = new Hyperlink
                {
                    UnderlineStyle = UnderlineStyle.None,
                    Foreground = authorBrush
                };
                authorLink.Inlines.Add(new Run { Text = uname, FontWeight = FontWeights.SemiBold });
                authorLink.Click += (_, _) =>
                {
                    if (WinUiHorizontalSwipe.ShouldSuppressTap) return;
                    MarkHyperlinkClicked();
                    AppShell.OpenUserSpace(uid, uname);
                };
                p.Inlines.Add(authorLink);
            }
            else
            {
                p.Inlines.Add(new Run
                {
                    Text = sub.UserName,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = authorBrush
                });
            }

            if (sub.IsUp)
            {
                var upBadge = new Border
                {
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(4, 0, 4, 1),
                    Margin = new Thickness(4, 0, 2, -2),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = Application.Current.Resources["BiliUpBadgeBrush"] as Brush,
                    Child = new TextBlock
                    {
                        Text = "UP",
                        FontSize = 9,
                        FontWeight = FontWeights.Bold,
                        Foreground = new SolidColorBrush(Microsoft.UI.Colors.White)
                    }
                };
                p.Inlines.Add(new InlineUIContainer { Child = upBadge });
            }

            if (sub.IsUpLiked && !sub.IsUp)
            {
                var upLikedPill = new Border
                {
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(4, 0, 4, 1),
                    Margin = new Thickness(4, 0, 2, -2),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = Application.Current.Resources["BiliAccentSoftFillBrush"] as Brush,
                    Child = new TextBlock
                    {
                        Text = "UP赞",
                        FontSize = 9,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = Application.Current.Resources["BiliAccentTextBrush"] as Brush
                    }
                };
                p.Inlines.Add(new InlineUIContainer { Child = upLikedPill });
            }

            p.Inlines.Add(new Run
            {
                Text = sub.IsReplyToSomeone ? " " : "：",
                FontWeight = FontWeights.SemiBold,
                Foreground = authorBrush
            });
        }

        AppendCommentBody(p, sub, text);
    }

    /// <summary>渲染直播间聊天弹幕正文（支持 [花]/[dog]/收藏集内联表情图片、可点击 @提及蓝链、链接与回复前缀）。</summary>
    public void RenderLiveChat(LiveChatEntry? entry)
    {
        _rtb.Blocks.Clear();
        var p = new Paragraph();
        _rtb.Blocks.Add(p);

        if (entry == null)
        {
            _rawPlainText = "";
            return;
        }

        var text = entry.Text ?? "";
        _rawPlainText = text;
        if (!string.IsNullOrWhiteSpace(entry.ReplyUserName))
        {
            var rName = entry.ReplyUserName;
            var rMid = entry.ReplyMid;
            p.Inlines.Add(CreateBlueLink(
                $"@{rName} ",
                () => _ = BiliLinkRouter.OpenMentionAsync(rName, rMid),
                semiBold: true,
                tooltip: $"进入 {rName} 的主页"));
        }

        if (text.Contains('['))
            CoreSvc.Api.PopulateLiveKnownEmotes(entry);

        AppendTextWithEmotes(p, text, entry.Emotes, mentionMids: null, parseTimestamps: false);
    }

    private void AppendCommentBody(Paragraph p, CommentItem? item, string text)
    {
        if (string.IsNullOrEmpty(text)) return;

        // 兜底补全已知表情包字典（比如刚发出回显未附带 emote 字段时）
        if (item != null && text.Contains('['))
            CoreSvc.Api.PopulateKnownEmotes(item);

        AppendTextWithEmotes(p, text, item?.Emotes, item?.MentionMids, parseTimestamps: EnableTimestamps);
    }

    /// <summary>渲染动态富文本节点（含内联表情图、#话题#、@提及、超链接，并对纯文本节点补全蓝链识别），空节点回退富文本解析。</summary>
    public void RenderDynamic(IReadOnlyList<DynamicRichNode>? nodes, string? fallbackText)
    {
        _rtb.Blocks.Clear();
        var p = new Paragraph();
        _rtb.Blocks.Add(p);

        if (nodes == null || nodes.Count == 0)
        {
            _rawPlainText = fallbackText ?? "";
            if (!string.IsNullOrEmpty(_rawPlainText))
                AppendTokenizedText(p, _rawPlainText, mentionMids: null, parseTimestamps: EnableTimestamps);
            return;
        }

        var sb = new StringBuilder();
        var baseFont = _rtb.FontSize > 0 ? _rtb.FontSize : 14;
        foreach (var node in nodes)
        {
            if (!string.IsNullOrEmpty(node.Text)) sb.Append(node.Text);

            if (node.IsEmoji && !string.IsNullOrWhiteSpace(node.Emoji))
            {
                var side = Math.Round(baseFont * 1.5);
                var img = new Image
                {
                    Width = side,
                    Height = side,
                    Stretch = Stretch.Uniform,
                    Margin = new Thickness(1, 0, 1, -3),
                    VerticalAlignment = VerticalAlignment.Center
                };
                if (!string.IsNullOrEmpty(node.Text))
                    ToolTipService.SetToolTip(img, node.Text);
                WinUiImageCache.SetDecodeWidth(img, (int)Math.Ceiling(side * 2.5));
                WinUiImageCache.SetUrl(img, node.Emoji);
                p.Inlines.Add(new InlineUIContainer { Child = img });
                continue;
            }

            if (node.IsTopic || node.IsMention || node.IsLink)
            {
                var captured = node;
                var tip = node.IsMention
                    ? $"进入 {node.Text.TrimStart('@')} 的主页"
                    : node.IsLink && !string.IsNullOrWhiteSpace(node.JumpUrl)
                        ? node.JumpUrl
                        : null;
                p.Inlines.Add(CreateBlueLink(
                    node.Text,
                    () =>
                    {
                        if (DynamicNodeActivated != null)
                        {
                            DynamicNodeActivated.Invoke(captured);
                        }
                        else if (captured.IsMention)
                        {
                            long.TryParse(captured.Rid, out var mid);
                            _ = BiliLinkRouter.OpenMentionAsync(captured.Text, mid);
                        }
                        else if (captured.IsTopic)
                        {
                            AppShell.OpenSearch(captured.Text.Trim('#'));
                        }
                        else if (captured.IsLink && !string.IsNullOrWhiteSpace(captured.JumpUrl))
                        {
                            _ = BiliLinkRouter.TryOpenAsync(captured.JumpUrl, captured.Text, fallbackBrowser: true);
                        }
                    },
                    tooltip: tip));
                continue;
            }

            if (!string.IsNullOrEmpty(node.Text))
                AppendTokenizedText(p, node.Text, mentionMids: null, parseTimestamps: EnableTimestamps);
        }

        _rawPlainText = sb.Length > 0 ? sb.ToString() : (fallbackText ?? "");
    }

    private void AppendTextWithEmotes(
        Paragraph p,
        string text,
        IReadOnlyDictionary<string, CommentEmote>? emotes,
        IReadOnlyDictionary<string, long>? mentionMids,
        bool parseTimestamps)
    {
        if (emotes == null || emotes.Count == 0 || !text.Contains('['))
        {
            AppendTokenizedText(p, text, mentionMids, parseTimestamps);
            return;
        }

        var buf = new StringBuilder();
        void Flush()
        {
            if (buf.Length == 0) return;
            AppendTokenizedText(p, buf.ToString(), mentionMids, parseTimestamps);
            buf.Clear();
        }

        var fontSize = _rtb.FontSize > 0 ? _rtb.FontSize : 14;
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '[')
            {
                var end = text.IndexOf(']', i + 1);
                if (end > i && end - i <= 40)
                {
                    var token = text.Substring(i, end - i + 1);
                    if (emotes.TryGetValue(token, out var emote) && !string.IsNullOrWhiteSpace(emote.PreferredUrl))
                    {
                        Flush();
                        // 1:1 原版比例：普通小黄脸 1.55x，收藏集/联动大表情(size>=2) 2.5x（清晰醒目）
                        var scale = emote.Size > 1 ? 2.5 : 1.55;
                        var side = Math.Round(fontSize * scale);
                        var img = new Image
                        {
                            Width = side,
                            Height = side,
                            Stretch = Stretch.Uniform,
                            Margin = new Thickness(emote.Size > 1 ? 2 : 1, 0, emote.Size > 1 ? 2 : 1, emote.Size > 1 ? -6 : -3),
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        ToolTipService.SetToolTip(img, token);
                        var url = emote.PreferredUrl;
                        WinUiImageCache.SetDecodeWidth(img, url.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) ? 0 : (int)Math.Ceiling(side * 2.5));
                        WinUiImageCache.SetUrl(img, url);
                        p.Inlines.Add(new InlineUIContainer { Child = img });
                        i = end + 1;
                        continue;
                    }
                }
            }
            buf.Append(text[i]);
            i++;
        }
        Flush();
    }

    private void AppendTokenizedText(
        Paragraph p,
        string text,
        IReadOnlyDictionary<string, long>? mentionMids,
        bool parseTimestamps)
    {
        if (string.IsNullOrEmpty(text)) return;

        var tokens = RichTextTokenParser.Tokenize(
            text,
            enableLinks: EnableLinks,
            enableMentions: EnableMentions,
            enableTimestamps: parseTimestamps);

        foreach (var tok in tokens)
        {
            switch (tok.Kind)
            {
                case RichTextTokenKind.Mention:
                {
                    var targetName = tok.Target;
                    long knownMid = 0;
                    if (mentionMids != null && mentionMids.TryGetValue(targetName, out var found))
                        knownMid = found;
                    p.Inlines.Add(CreateBlueLink(
                        tok.Text,
                        () => _ = BiliLinkRouter.OpenMentionAsync(targetName, knownMid),
                        tooltip: $"进入 {targetName} 的主页"));
                    break;
                }
                case RichTextTokenKind.Url:
                {
                    var url = tok.Target;
                    var display = tok.Text;
                    p.Inlines.Add(CreateBlueLink(
                        display,
                        () => _ = BiliLinkRouter.TryOpenAsync(url, display, fallbackBrowser: true),
                        tooltip: url));
                    break;
                }
                case RichTextTokenKind.BiliId:
                {
                    var id = tok.Target;
                    var display = tok.Text;
                    p.Inlines.Add(CreateBlueLink(
                        display,
                        () => _ = BiliLinkRouter.TryOpenAsync(id, display, fallbackBrowser: false),
                        tooltip: $"站内跳转 {id}"));
                    break;
                }
                case RichTextTokenKind.Timestamp:
                {
                    var sec = tok.TimestampSeconds;
                    p.Inlines.Add(CreateBlueLink(
                        tok.Text,
                        () => TimestampClicked?.Invoke(sec),
                        semiBold: true,
                        tooltip: $"空降至 {tok.Text}"));
                    break;
                }
                default:
                    p.Inlines.Add(new Run { Text = tok.Text });
                    break;
            }
        }
    }
}
