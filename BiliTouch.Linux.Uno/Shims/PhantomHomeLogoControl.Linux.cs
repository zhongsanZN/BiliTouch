using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SkiaSharp;
using Uno.WinUI.Graphics2DSK;
using Windows.Foundation;
using Windows.UI;

namespace BiliTouch.WinUI.Controls;

/// <summary>
/// Linux/Skia 1:1 复刻原版 PhantomHomeLogoControl：
/// 解析 Assets/Skins/PhantomBladeZero/HomeLogo.xaml 全部书法矢量路径并用 SKCanvas 抗锯齿渲染。
/// </summary>
public sealed class PhantomHomeLogoControl : Grid
{
    private const float ViewBoxW = 186f;
    private const float ViewBoxH = 84f;
    private const float PreferredW = 150f;
    private const float PreferredH = 68f;

    private static readonly Regex GeomRegex = new(@"(?<!Clip)Geometry=""([^""]+)""", RegexOptions.Compiled);
    private static SKPath? _cachedLogoPath;
    private static bool _pathsLoaded;

    private LogoCanvas? _canvas;

    private sealed class LogoCanvas(PhantomHomeLogoControl owner) : SKCanvasElement
    {
        protected override void RenderOverride(SKCanvas canvas, Size area) =>
            owner.RenderSkia(canvas, (float)area.Width, (float)area.Height);
    }

    public PhantomHomeLogoControl()
    {
        IsHitTestVisible = false;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        WinUiThemeManager.SkinChanged -= UpdateVisibilityAndInvalidate;
        WinUiThemeManager.ThemeChanged -= UpdateVisibilityAndInvalidate;
        WinUiThemeManager.SkinChanged += UpdateVisibilityAndInvalidate;
        WinUiThemeManager.ThemeChanged += UpdateVisibilityAndInvalidate;
        UpdateVisibilityAndInvalidate();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        WinUiThemeManager.SkinChanged -= UpdateVisibilityAndInvalidate;
        WinUiThemeManager.ThemeChanged -= UpdateVisibilityAndInvalidate;
    }

    public void UpdateVisibilityAndInvalidate()
    {
        var active = WinUiThemeManager.IsPhantomBlade;
        Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (!active) return;

        EnsureCanvas();
        _canvas?.Invalidate();
    }

    private void EnsureCanvas()
    {
        if (_canvas != null) return;
        _canvas = new LogoCanvas(this)
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false
        };
        Children.Add(_canvas);
    }

    private void RenderSkia(SKCanvas canvas, float w, float h)
    {
        if (!WinUiThemeManager.IsPhantomBlade || w <= 2 || h <= 2) return;
        var path = EnsureLogoPath();
        if (path == null) return;

        var downScale = Math.Min(1f, Math.Min(w / PreferredW, h / PreferredH));
        var drawW = PreferredW * downScale;
        var drawH = PreferredH * downScale;
        var ox = (w - drawW) * 0.5f;
        var oy = (h - drawH) * 0.5f;

        var uniform = Math.Min(drawW / ViewBoxW, drawH / ViewBoxH);
        var fittedW = ViewBoxW * uniform;
        var fittedH = ViewBoxH * uniform;
        var tx = ox + (drawW - fittedW) * 0.5f;
        var ty = oy + (drawH - fittedH) * 0.5f;

        var baseColor = Application.Current.Resources["BiliTextPrimaryBrush"] is SolidColorBrush scb
            ? scb.Color
            : (WinUiThemeManager.IsDark ? Color.FromArgb(255, 240, 240, 240) : Color.FromArgb(255, 26, 26, 26));
        var ink = new SKColor(baseColor.R, baseColor.G, baseColor.B, 0xE0);

        canvas.Save();
        canvas.Translate(tx, ty);
        canvas.Scale(uniform);
        using var paint = new SKPaint { Color = ink, IsAntialias = true, Style = SKPaintStyle.Fill };
        canvas.DrawPath(path, paint);
        canvas.Restore();
    }

    private static SKPath? EnsureLogoPath()
    {
        if (_pathsLoaded) return _cachedLogoPath;
        _pathsLoaded = true;
        try
        {
            var filePath = Path.Combine(AppContext.BaseDirectory, "Assets", "Skins", WinUiThemeManager.SkinPhantomBlade, "HomeLogo.xaml");
            if (!File.Exists(filePath)) return null;
            var content = File.ReadAllText(filePath);
            var combined = new SKPath { FillType = SKPathFillType.Winding };
            foreach (Match m in GeomRegex.Matches(content))
                AppendSvgPath(combined, m.Groups[1].Value);
            _cachedLogoPath = combined;
        }
        catch { }
        return _cachedLogoPath;
    }

    private static void AppendSvgPath(SKPath pb, string data)
    {
        int i = 0, len = data.Length;
        char cmd = '\0';
        float cx = 0, cy = 0, sx = 0, sy = 0;
        bool inFigure = false;

        void SkipSep()
        {
            while (i < len && (data[i] == ' ' || data[i] == ',' || data[i] == '\t' || data[i] == '\r' || data[i] == '\n'))
                i++;
        }

        bool HasNumber()
        {
            SkipSep();
            if (i >= len) return false;
            var ch = data[i];
            return (ch >= '0' && ch <= '9') || ch == '-' || ch == '+' || ch == '.';
        }

        float ReadFloat()
        {
            SkipSep();
            int start = i;
            if (i < len && (data[i] == '-' || data[i] == '+')) i++;
            while (i < len && data[i] >= '0' && data[i] <= '9') i++;
            if (i < len && data[i] == '.')
            {
                i++;
                while (i < len && data[i] >= '0' && data[i] <= '9') i++;
            }
            if (i < len && (data[i] == 'e' || data[i] == 'E'))
            {
                i++;
                if (i < len && (data[i] == '-' || data[i] == '+')) i++;
                while (i < len && data[i] >= '0' && data[i] <= '9') i++;
            }
            if (i == start) return 0f;
            float.TryParse(data.AsSpan(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out var v);
            return v;
        }

        while (i < len)
        {
            SkipSep();
            if (i >= len) break;
            var ch = data[i];
            if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z'))
            {
                i++;
                if (ch == 'F' || ch == 'f') { if (HasNumber()) _ = ReadFloat(); continue; }
                cmd = ch;
            }

            switch (cmd)
            {
                case 'M':
                    if (!HasNumber()) { i++; break; }
                    cx = ReadFloat(); cy = ReadFloat();
                    sx = cx; sy = cy;
                    pb.MoveTo(cx, cy);
                    inFigure = true;
                    cmd = 'L';
                    break;
                case 'L':
                    if (!HasNumber()) { i++; break; }
                    cx = ReadFloat(); cy = ReadFloat();
                    if (!inFigure) { pb.MoveTo(cx, cy); sx = cx; sy = cy; inFigure = true; }
                    else pb.LineTo(cx, cy);
                    break;
                case 'H':
                    if (!HasNumber()) { i++; break; }
                    cx = ReadFloat();
                    if (inFigure) pb.LineTo(cx, cy);
                    break;
                case 'V':
                    if (!HasNumber()) { i++; break; }
                    cy = ReadFloat();
                    if (inFigure) pb.LineTo(cx, cy);
                    break;
                case 'C':
                    if (!HasNumber()) { i++; break; }
                    var x1 = ReadFloat(); var y1 = ReadFloat();
                    var x2 = ReadFloat(); var y2 = ReadFloat();
                    cx = ReadFloat(); cy = ReadFloat();
                    if (inFigure) pb.CubicTo(x1, y1, x2, y2, cx, cy);
                    break;
                case 'Z':
                case 'z':
                    if (inFigure) { pb.Close(); inFigure = false; cx = sx; cy = sy; }
                    cmd = '\0';
                    break;
                default:
                    i++;
                    break;
            }
        }
    }
}
