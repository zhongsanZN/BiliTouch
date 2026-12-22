using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text.RegularExpressions;
using BiliTouch.WinUI.Services;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace BiliTouch.WinUI.Controls;

/// <summary>
/// 1:1 复刻原版 WPF Assets/Skins/PhantomBladeZero/HomeLogo.xaml 的「影之刃零」水墨书法矢量 Logo。
/// 通过 Win2D CanvasGeometry 合并单次 GPU 渲染，自动跟随 TextPrimaryBrush 深浅色切换。
/// </summary>
public sealed class PhantomHomeLogoControl : Grid
{
    private const float ViewBoxW = 186f;
    private const float ViewBoxH = 84f;
    private const float PreferredW = 150f;
    private const float PreferredH = 68f;

    private static readonly Regex GeomRegex = new(@"(?<!Clip)Geometry=""([^""]+)""", RegexOptions.Compiled);
    private static List<string>? _cachedPaths;

    private CanvasControl? _canvas;
    private CanvasGeometry? _logoGeometry;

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
        if (_canvas != null)
        {
            _canvas.CreateResources -= OnCreateResources;
            _canvas.Draw -= OnDraw;
            _canvas.RemoveFromVisualTree();
            _canvas = null;
        }
        _logoGeometry?.Dispose();
        _logoGeometry = null;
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
        _canvas = new CanvasControl
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false
        };
        _canvas.CreateResources += OnCreateResources;
        _canvas.Draw += OnDraw;
        Children.Add(_canvas);
    }

    private void OnCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
    {
        _logoGeometry?.Dispose();
        _logoGeometry = BuildLogoGeometry(sender);
    }

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (!WinUiThemeManager.IsPhantomBlade || _logoGeometry == null) return;
        var w = (float)sender.ActualWidth;
        var h = (float)sender.ActualHeight;
        if (w <= 2 || h <= 2) return;

        // 匹配 WPF <Viewbox StretchDirection="DownOnly"><Rectangle Width="150" Height="68" .../></Viewbox>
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
        var ink = Color.FromArgb(0xE0, baseColor.R, baseColor.G, baseColor.B);

        var ds = args.DrawingSession;
        ds.Antialiasing = CanvasAntialiasing.Antialiased;
        ds.Transform = Matrix3x2.CreateScale(uniform) * Matrix3x2.CreateTranslation(tx, ty);
        ds.FillGeometry(_logoGeometry, ink);
    }

    private static List<string> LoadPaths()
    {
        if (_cachedPaths != null) return _cachedPaths;
        var list = new List<string>(300);
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Skins", WinUiThemeManager.SkinPhantomBlade, "HomeLogo.xaml");
            if (File.Exists(path))
            {
                var content = File.ReadAllText(path);
                foreach (Match m in GeomRegex.Matches(content))
                    list.Add(m.Groups[1].Value);
            }
        }
        catch { }
        _cachedPaths = list;
        return list;
    }

    private static CanvasGeometry? BuildLogoGeometry(ICanvasResourceCreator device)
    {
        var paths = LoadPaths();
        if (paths.Count == 0) return null;

        var geoms = new List<CanvasGeometry>(paths.Count);
        foreach (var d in paths)
        {
            var g = ParseSvgPath(device, d);
            if (g != null) geoms.Add(g);
        }
        if (geoms.Count == 0) return null;

        var group = CanvasGeometry.CreateGroup(device, geoms.ToArray(), CanvasFilledRegionDetermination.Winding);
        foreach (var g in geoms) g.Dispose();
        return group;
    }

    /// <summary>轻量解析 HomeLogo.xaml 中使用的 SVG 绝对路径指令（F1/M/L/H/V/C/Z）。</summary>
    private static CanvasGeometry? ParseSvgPath(ICanvasResourceCreator device, string data)
    {
        using var pb = new CanvasPathBuilder(device);
        pb.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);

        int i = 0;
        int len = data.Length;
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
                if (ch == 'F' || ch == 'f')
                {
                    if (HasNumber()) _ = ReadFloat();
                    continue;
                }
                cmd = ch;
            }

            switch (cmd)
            {
                case 'M':
                    if (!HasNumber()) { i++; break; }
                    if (inFigure) { pb.EndFigure(CanvasFigureLoop.Open); inFigure = false; }
                    cx = ReadFloat(); cy = ReadFloat();
                    sx = cx; sy = cy;
                    pb.BeginFigure(cx, cy);
                    inFigure = true;
                    cmd = 'L';
                    break;
                case 'L':
                    if (!HasNumber()) { i++; break; }
                    cx = ReadFloat(); cy = ReadFloat();
                    if (!inFigure) { pb.BeginFigure(cx, cy); sx = cx; sy = cy; inFigure = true; }
                    else pb.AddLine(cx, cy);
                    break;
                case 'H':
                    if (!HasNumber()) { i++; break; }
                    cx = ReadFloat();
                    if (inFigure) pb.AddLine(cx, cy);
                    break;
                case 'V':
                    if (!HasNumber()) { i++; break; }
                    cy = ReadFloat();
                    if (inFigure) pb.AddLine(cx, cy);
                    break;
                case 'C':
                    if (!HasNumber()) { i++; break; }
                    var x1 = ReadFloat(); var y1 = ReadFloat();
                    var x2 = ReadFloat(); var y2 = ReadFloat();
                    cx = ReadFloat(); cy = ReadFloat();
                    if (inFigure) pb.AddCubicBezier(new Vector2(x1, y1), new Vector2(x2, y2), new Vector2(cx, cy));
                    break;
                case 'Z':
                case 'z':
                    if (inFigure)
                    {
                        pb.EndFigure(CanvasFigureLoop.Closed);
                        inFigure = false;
                        cx = sx; cy = sy;
                    }
                    cmd = '\0';
                    break;
                default:
                    i++;
                    break;
            }
        }

        if (inFigure) pb.EndFigure(CanvasFigureLoop.Open);
        return CanvasGeometry.CreatePath(pb);
    }
}
