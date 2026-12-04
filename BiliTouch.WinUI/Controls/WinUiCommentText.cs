using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using BiliTouch.Helpers;
using BiliTouch.Models;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace BiliTouch.WinUI.Controls;

/// <summary>
/// 1:1 复刻原版 WPF Views/Controls/CommentText.cs + DynamicRichText.cs：
/// 基于 RichTextBlock 支持文本拖选复制、@提及高亮、小黄脸内联图片、收藏集/联动大表情（size>=2 放大渲染）、
/// 动态 GIF 表情原生播放、以及动态话题/链接可点击节点。
/// </summary>
public sealed class WinUiCommentText : UserControl
{
    private static readonly Regex TimestampRegex = new(
        @"(?<![\d:])(?:(?<h>[0-9]|1[0-9]|2[0-3])[:：])?(?<m>[0-5]?\d)[:：](?<s>[0-5]\d)(?![\d:])",
        RegexOptions.Compiled);

    private readonly RichTextBlock _rtb;

    public event Action<DynamicRichNode>? DynamicNodeActivated;
    public event Action<double>? TimestampClicked;
    public bool EnableTimestamps { get; set; }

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

        var flyout = new MenuFlyout();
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
        flyout.Items.Add(copyItem);
        _rtb.ContextFlyout = flyout;

        Content = _rtb;
    }

    /// <summary>渲染评论正文（支持前缀、@提及高亮、小表情与收藏集大表情图片、GIF 动图表情）。</summary>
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
    /// 并支持 UP主赞 徽标、@提及高亮与表情渲染。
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
            p.Inlines.Add(new Run
            {
                Text = sub.UserName,
                FontWeight = FontWeights.SemiBold,
                Foreground = authorBrush
            });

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

    /// <summary>渲染直播间聊天弹幕正文（支持 [花]/[dog]/收藏集内联表情图片、@提及高亮与回复前缀）。</summary>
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
            var accent = Application.Current.Resources["BiliAccentTextBrush"] as Brush;
            p.Inlines.Add(new Run
            {
                Text = $"@{entry.ReplyUserName} ",
                FontWeight = FontWeights.SemiBold,
                Foreground = accent
            });
        }

        if (text.Contains('['))
            CoreSvc.Api.PopulateLiveKnownEmotes(entry);

        var emotes = entry.Emotes;
        var hasEmotes = emotes != null && emotes.Count > 0;
        var hasMentions = text.Contains('@');
        if (!hasEmotes && !hasMentions)
        {
            p.Inlines.Add(new Run { Text = text });
            return;
        }

        var mentionBrush = Application.Current.Resources["BiliAccentTextBrush"] as Brush;
        var segments = hasMentions
            ? MentionParser.Split(text)
            : new List<(string Text, bool IsMention)> { (text, false) };

        foreach (var (segText, isMention) in segments)
        {
            if (isMention)
            {
                var run = new Run { Text = segText };
                if (mentionBrush != null) run.Foreground = mentionBrush;
                p.Inlines.Add(run);
                continue;
            }
            AppendTextWithEmotes(p, segText, emotes);
        }
    }

    private void AppendCommentBody(Paragraph p, CommentItem? item, string text)
    {
        if (string.IsNullOrEmpty(text)) return;

        var mentionBrush = Application.Current.Resources["BiliAccentTextBrush"] as Brush;

        // 兜底补全已知表情包字典（比如刚发出回显未附带 emote 字段时）
        if (item != null && text.Contains('['))
            CoreSvc.Api.PopulateKnownEmotes(item);

        var emotes = item?.Emotes;
        var hasEmotes = emotes != null && emotes.Count > 0;
        var hasMentions = text.Contains('@');
        var hasTimestampCandidate = EnableTimestamps && (text.Contains(':') || text.Contains('：'));

        if (!hasEmotes && !hasMentions && !hasTimestampCandidate)
        {
            p.Inlines.Add(new Run { Text = text });
            return;
        }

        var segments = hasMentions
            ? MentionParser.Split(text)
            : new List<(string Text, bool IsMention)> { (text, false) };

        foreach (var (segText, isMention) in segments)
        {
            if (isMention)
            {
                var run = new Run { Text = segText };
                if (mentionBrush != null) run.Foreground = mentionBrush;
                p.Inlines.Add(run);
                continue;
            }
            AppendTextWithEmotes(p, segText, emotes, parseTimestamps: EnableTimestamps);
        }
    }

    /// <summary>渲染动态富文本节点（含内联表情图、#话题#、@提及、超链接），空节点回退纯文本。</summary>
    public void RenderDynamic(IReadOnlyList<DynamicRichNode>? nodes, string? fallbackText)
    {
        _rtb.Blocks.Clear();
        var p = new Paragraph();
        _rtb.Blocks.Add(p);

        var accent = Application.Current.Resources["BiliAccentTextBrush"] as Brush;
        if (nodes == null || nodes.Count == 0)
        {
            _rawPlainText = fallbackText ?? "";
            if (!string.IsNullOrEmpty(_rawPlainText))
            {
                foreach (var seg in MentionParser.Split(_rawPlainText))
                {
                    var run = new Run { Text = seg.Text };
                    if (seg.IsMention && accent != null) run.Foreground = accent;
                    p.Inlines.Add(run);
                }
            }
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
                var link = new Hyperlink { UnderlineStyle = UnderlineStyle.None };
                if (accent != null) link.Foreground = accent;
                link.Inlines.Add(new Run { Text = node.Text });
                link.Click += (_, _) => DynamicNodeActivated?.Invoke(captured);
                p.Inlines.Add(link);
                continue;
            }

            if (!string.IsNullOrEmpty(node.Text))
                p.Inlines.Add(new Run { Text = node.Text });
        }

        _rawPlainText = sb.Length > 0 ? sb.ToString() : (fallbackText ?? "");
    }

    private void AppendTextWithEmotes(Paragraph p, string text, IReadOnlyDictionary<string, CommentEmote>? emotes, bool parseTimestamps = false)
    {
        if (emotes == null || emotes.Count == 0 || !text.Contains('['))
        {
            AppendPlainTextOrTimestamps(p, text, parseTimestamps);
            return;
        }

        var buf = new StringBuilder();
        void Flush()
        {
            if (buf.Length == 0) return;
            AppendPlainTextOrTimestamps(p, buf.ToString(), parseTimestamps);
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

    private void AppendPlainTextOrTimestamps(Paragraph p, string text, bool parseTimestamps)
    {
        if (!parseTimestamps || (!text.Contains(':') && !text.Contains('：')))
        {
            p.Inlines.Add(new Run { Text = text });
            return;
        }

        var accent = Application.Current.Resources["BiliAccentTextBrush"] as Brush;
        var lastIdx = 0;
        foreach (Match m in TimestampRegex.Matches(text))
        {
            if (m.Index > lastIdx)
                p.Inlines.Add(new Run { Text = text.Substring(lastIdx, m.Index - lastIdx) });

            var h = m.Groups["h"].Success ? int.Parse(m.Groups["h"].Value) : 0;
            var min = int.Parse(m.Groups["m"].Value);
            var sec = int.Parse(m.Groups["s"].Value);
            var totalSeconds = h * 3600 + min * 60 + sec;

            var link = new Hyperlink { UnderlineStyle = UnderlineStyle.None };
            if (accent != null) link.Foreground = accent;
            link.Inlines.Add(new Run { Text = m.Value, FontWeight = FontWeights.SemiBold });
            link.Click += (_, _) => TimestampClicked?.Invoke(totalSeconds);
            p.Inlines.Add(link);
            lastIdx = m.Index + m.Length;
        }
        if (lastIdx < text.Length)
            p.Inlines.Add(new Run { Text = text[lastIdx..] });
    }
}
