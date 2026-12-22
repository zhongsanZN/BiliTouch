using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.WinUI.Controls;
using BiliTouch.WinUI.Services;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace BiliTouch.WinUI.Helpers;

/// <summary>
/// 点播视频与直播间共用的弹幕样式选择器（颜色 / 模式 / 字号）与颜文字快捷面板，
/// 让发弹幕体验与评论输入面板保持同样完整与一致。
/// </summary>
public static class DanmakuComposerHelper
{
    public static readonly (uint Rgb, string Name)[] ColorPalette =
    [
        (0xFFFFFFu, "纯白"),
        (0xFE0302u, "鲜红"),
        (0xFF7204u, "活力橙"),
        (0xFFAA02u, "金黄"),
        (0xFFD302u, "明黄"),
        (0xFFFF00u, "柠檬黄"),
        (0xA0EE00u, "荧光绿"),
        (0x00CD00u, "嫩绿"),
        (0x019899u, "青绿"),
        (0x4266BEu, "靛蓝"),
        (0x89D5FFu, "天蓝"),
        (0xCC0273u, "玫红"),
        (0xFB7299u, "哔哩粉"),
        (0x9B9B9Bu, "雅灰")
    ];

    public static readonly (int Mode, string Label)[] ModeOptions =
    [
        (1, "滚动"),
        (5, "顶部"),
        (4, "底部")
    ];

    public static readonly (int Size, string Label)[] FontSizeOptions =
    [
        (18, "小"),
        (25, "标准"),
        (36, "大")
    ];

    public static readonly string[] ClassicKaomojis =
    [
        "(⌒▽⌒)", "（￣▽￣）", "(=・ω・=)", "(｀・ω・´)", "(〜￣△￣)〜", "(･∀･)",
        "(°∀°)ﾉ", "(￣3￣)", "╮(￣▽￣)╭", "( ´_ゝ｀)", "←_←", "→_→",
        "(<_<)", "(>_>)", "(;¬_¬)", "(\"▔□▔)/", "(ﾟДﾟ≡ﾟдﾟ)!?", "Σ(ﾟдﾟ;)",
        "Σ( ￣□￣||)", "(´；ω；`)", "（/TДT)/", "(^・ω・^ )", "(｡･ω･｡)", "(●￣(ｴ)￣●)",
        "ε=ε=(ノ≧∇≦)ノ", "(´･_･`)", "(-_-#)", "（￣へ￣）", "(￣ε(#￣) Σ", "ヽ(`Д´)ﾉ",
        "（#-_-)┯━┯", "(╯°口°)╯(┴—┴", "←◡←", "( ♥д♥)", "_(:3」∠)_", "Σ>―(〃°ω°〃)♡→",
        "⁄(⁄ ⁄•⁄ω⁄•⁄ ⁄)⁄", "(╬ﾟдﾟ)▄︻┻┳═一", "･*･:≡(　ε:)", "(笑)", "(汗)", "(泣)", "(苦笑)"
    ];

    public static Color RgbToColor(uint rgb) =>
        Color.FromArgb(255, (byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));

    public static string ModeShortLabel(int mode) => mode switch
    {
        5 => "顶部",
        4 => "底部",
        _ => "滚动"
    };

    public static bool TryParseHexColor(string? input, out uint rgb)
    {
        rgb = 0xFFFFFFu;
        if (string.IsNullOrWhiteSpace(input)) return false;
        var s = input.Trim().TrimStart('#');
        if (s.Length != 6) return false;
        return uint.TryParse(s, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out rgb);
    }

    /// <summary>构建完整的弹幕样式选择内容（字号 + 位置模式 + 14 经典色板 + 自定义十六进制色值 + 实时预览）。</summary>
    public static FrameworkElement BuildStyleFlyoutContent(
        uint initialColor,
        int initialMode,
        int initialFontSize,
        Action<uint, int, int> onStyleChanged,
        bool showFontSize = true)
    {
        var curColor = initialColor & 0xFFFFFFu;
        var curMode = initialMode is 1 or 4 or 5 ? initialMode : 1;
        var curSize = initialFontSize is 18 or 25 or 36 ? initialFontSize : 25;

        var accentStyle = Application.Current.Resources["BiliAccentButtonStyle"] as Style;
        var subtleStyle = Application.Current.Resources["BiliSubtleButtonStyle"] as Style;
        var secondaryBrush = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush;
        var cardBg = Application.Current.Resources["BiliControlFillDefaultBrush"] as Brush;

        var root = new StackPanel { Spacing = 10, Width = 286 };

        var previewText = new TextBlock
        {
            Text = "弹幕样式预览 · 233333",
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var previewBox = new Border
        {
            Height = 36,
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(0xDD, 0x18, 0x18, 0x1E)),
            Child = previewText
        };
        root.Children.Add(previewBox);

        var hexBox = new TextBox
        {
            Text = $"#{curColor:X6}",
            PlaceholderText = "#FFFFFF",
            MaxLength = 7,
            Width = 96,
            FontSize = 12,
            MinHeight = 30,
            Height = 30,
            Padding = new Thickness(8, 4, 8, 4)
        };
        var hexUpdating = false;

        var modeButtons = new List<(int mode, Button btn)>();
        var sizeButtons = new List<(int size, Button btn)>();
        var colorButtons = new List<(uint rgb, Border ring)>();

        void RefreshVisuals()
        {
            previewText.Foreground = new SolidColorBrush(RgbToColor(curColor));
            previewText.FontSize = curSize switch { 18 => 12.5, 36 => 16.5, _ => 14.5 };
            previewText.Text = $"[{ModeShortLabel(curMode)}] 弹幕样式预览 · 233333";

            foreach (var (m, btn) in modeButtons)
                btn.Style = m == curMode ? accentStyle : subtleStyle;
            foreach (var (s, btn) in sizeButtons)
                btn.Style = s == curSize ? accentStyle : subtleStyle;
            foreach (var (rgb, ring) in colorButtons)
                ring.BorderBrush = rgb == curColor
                    ? (Application.Current.Resources["BiliAccentBrush"] as Brush ?? new SolidColorBrush(Colors.DeepPink))
                    : new SolidColorBrush(Colors.Transparent);

            if (!hexUpdating)
            {
                hexUpdating = true;
                hexBox.Text = $"#{curColor:X6}";
                hexUpdating = false;
            }
        }

        void Notify()
        {
            RefreshVisuals();
            onStyleChanged(curColor, curMode, curSize);
        }

        // 1. 弹幕位置模式
        var modeSection = new StackPanel { Spacing = 5 };
        modeSection.Children.Add(new TextBlock { Text = "弹幕位置", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = secondaryBrush });
        var modeRow = new Grid { ColumnSpacing = 6 };
        for (var i = 0; i < ModeOptions.Length; i++)
        {
            modeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var (m, label) = ModeOptions[i];
            var btn = new Button
            {
                Content = label,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(6, 5, 6, 5),
                FontSize = 12
            };
            btn.Click += (_, _) => { curMode = m; Notify(); };
            Grid.SetColumn(btn, i);
            modeRow.Children.Add(btn);
            modeButtons.Add((m, btn));
        }
        modeSection.Children.Add(modeRow);
        root.Children.Add(modeSection);

        // 2. 弹幕字号
        if (showFontSize)
        {
            var sizeSection = new StackPanel { Spacing = 5 };
            sizeSection.Children.Add(new TextBlock { Text = "弹幕字号", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = secondaryBrush });
            var sizeRow = new Grid { ColumnSpacing = 6 };
            for (var i = 0; i < FontSizeOptions.Length; i++)
            {
                sizeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var (sz, label) = FontSizeOptions[i];
                var btn = new Button
                {
                    Content = label,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(6, 5, 6, 5),
                    FontSize = 12
                };
                btn.Click += (_, _) => { curSize = sz; Notify(); };
                Grid.SetColumn(btn, i);
                sizeRow.Children.Add(btn);
                sizeButtons.Add((sz, btn));
            }
            sizeSection.Children.Add(sizeRow);
            root.Children.Add(sizeSection);
        }

        // 3. 14 经典色板 + 自定义色值
        var colorSection = new StackPanel { Spacing = 6 };
        var colorHead = new Grid();
        colorHead.Children.Add(new TextBlock
        {
            Text = "弹幕颜色",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = secondaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        hexBox.HorizontalAlignment = HorizontalAlignment.Right;
        hexBox.TextChanged += (_, _) =>
        {
            if (hexUpdating) return;
            if (TryParseHexColor(hexBox.Text, out var parsed) && parsed != curColor)
            {
                curColor = parsed;
                hexUpdating = true;
                Notify();
                hexUpdating = false;
            }
        };
        colorHead.Children.Add(hexBox);
        colorSection.Children.Add(colorHead);

        var paletteWrap = new WrapPanel { HorizontalSpacing = 6, VerticalSpacing = 6 };
        foreach (var (rgb, name) in ColorPalette)
        {
            var c = rgb;
            var swatch = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Background = new SolidColorBrush(RgbToColor(c)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x44, 0x80, 0x80, 0x80)),
                BorderThickness = new Thickness(1)
            };
            var ring = new Border
            {
                Padding = new Thickness(2),
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(2),
                Child = swatch
            };
            var btn = new Button
            {
                Padding = new Thickness(0),
                MinWidth = 30,
                MinHeight = 30,
                Background = cardBg,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(15),
                Content = ring
            };
            ToolTipService.SetToolTip(btn, $"{name} (#{c:X6})");
            btn.Click += (_, _) => { curColor = c; Notify(); };
            paletteWrap.Children.Add(btn);
            colorButtons.Add((c, ring));
        }
        colorSection.Children.Add(paletteWrap);
        root.Children.Add(colorSection);

        RefreshVisuals();
        return root;
    }

    /// <summary>构建点播弹幕颜文字快捷面板（优先合并服务端 B 站颜文字包，离线自动兜底内置经典颜文字）。</summary>
    public static FrameworkElement BuildKaomojiFlyoutContent(Action<string> onKaomojiSelected)
    {
        var subtleStyle = Application.Current.Resources["BiliSubtleButtonStyle"] as Style;
        var primaryBrush = Application.Current.Resources["BiliTextPrimaryBrush"] as Brush;
        var secondaryBrush = Application.Current.Resources["BiliTextSecondaryBrush"] as Brush;
        var kaomojiFont = new FontFamily("Segoe UI, Microsoft YaHei UI, Yu Gothic UI");

        var root = new StackPanel { Spacing = 8, Width = 336 };
        root.Children.Add(new TextBlock
        {
            Text = "颜文字（点击插入弹幕框）",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = secondaryBrush
        });

        var wrap = new WrapPanel { HorizontalSpacing = 4, VerticalSpacing = 4 };
        void RenderList(IEnumerable<string> items)
        {
            wrap.Children.Clear();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var txt in items)
            {
                if (string.IsNullOrWhiteSpace(txt) || !seen.Add(txt)) continue;
                var captured = txt;
                var btn = new Button
                {
                    Padding = new Thickness(9, 4, 9, 4),
                    MinHeight = 30,
                    Style = subtleStyle,
                    Content = new TextBlock
                    {
                        Text = captured,
                        FontSize = 12,
                        FontFamily = kaomojiFont,
                        Foreground = primaryBrush,
                        TextWrapping = TextWrapping.NoWrap
                    }
                };
                btn.Click += (_, _) => onKaomojiSelected(captured);
                wrap.Children.Add(btn);
            }
        }

        RenderList(ClassicKaomojis);

        var scroll = new ScrollViewer
        {
            MaxHeight = 220,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = wrap
        };
        root.Children.Add(scroll);

        // 异步补充 B 站服务端颜文字包（Type == 4），若成功则无感合并
        _ = LoadServerKaomojisAsync(root, RenderList);
        return root;
    }

    private static async Task LoadServerKaomojisAsync(FrameworkElement owner, Action<IEnumerable<string>> render)
    {
        try
        {
            var (ok, _, packages) = await CoreSvc.Api.GetReplyEmotePanelAsync("reply");
            if (!ok || packages == null) return;
            var server = packages
                .Where(p => p.Type == 4)
                .SelectMany(p => p.Emotes)
                .Select(e => e.Text)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .ToList();
            if (server.Count == 0) return;
            owner.DispatcherQueue?.TryEnqueue(() => render(server.Concat(ClassicKaomojis)));
        }
        catch { }
    }
}
