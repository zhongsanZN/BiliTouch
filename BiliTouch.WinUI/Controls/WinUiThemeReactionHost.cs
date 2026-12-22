using System;
using System.Collections.Generic;
using System.IO;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace BiliTouch.WinUI.Controls;

public enum WinUiThemeReaction { Like, Favorite, Coin }

/// <summary>
/// 1:1 复刻 v0.3 WPF ThemeReactionHost：在吉星派对与崩坏：星穹铁道主题下，
/// 点赞 / 投币 / 收藏 / 三连时在按钮上方以 740ms 弹性浮现主题精灵反馈动效（纯无交互覆层、零视频遮挡）。
/// </summary>
public sealed class WinUiThemeReactionHost : Canvas
{
    private readonly Grid _spriteHost;
    private readonly Image _poseOffImg;
    private readonly Image _poseOnImg;
    private readonly CompositeTransform _spriteTransform;
    private readonly DispatcherTimer _animTimer;

    private static readonly Dictionary<string, BitmapImage> BitmapCache = new(StringComparer.OrdinalIgnoreCase);

    private FrameworkElement? _anchor;
    private long _startTick;
    private long _lastStarted = long.MinValue / 2;
    private const double DurationMs = 740.0;

    public bool IsPlaying => _anchor != null;

    public WinUiThemeReactionHost()
    {
        IsHitTestVisible = false;
        _spriteTransform = new CompositeTransform { CenterX = 44, CenterY = 66 };
        _poseOffImg = new Image { Stretch = Stretch.Uniform, Width = 88, Height = 66 };
        _poseOnImg = new Image { Stretch = Stretch.Uniform, Width = 88, Height = 66 };

        _spriteHost = new Grid
        {
            Width = 88,
            Height = 66,
            Visibility = Visibility.Collapsed,
            RenderTransform = _spriteTransform,
            IsHitTestVisible = false
        };
        _spriteHost.Children.Add(_poseOffImg);
        _spriteHost.Children.Add(_poseOnImg);
        Children.Add(_spriteHost);

        _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _animTimer.Tick += OnAnimTick;

        Loaded += (_, _) =>
        {
            WinUiThemeManager.SkinChanged -= Clear;
            WinUiThemeManager.ThemeChanged -= Clear;
            WinUiThemeManager.SkinChanged += Clear;
            WinUiThemeManager.ThemeChanged += Clear;
        };
        Unloaded += (_, _) =>
        {
            WinUiThemeManager.SkinChanged -= Clear;
            WinUiThemeManager.ThemeChanged -= Clear;
            Clear();
        };
        SizeChanged += (_, _) => Clear();
    }

    public bool Show(WinUiThemeReaction action, FrameworkElement anchor)
    {
        if (!WinUiThemeManager.IsStarParty && !WinUiThemeManager.IsHonkaiStarRail) return false;
        if (!CoreSvc.Settings.SkinEffects) return false;
        if (!IsLoaded || anchor == null || anchor.Visibility != Visibility.Visible) return false;
        if (ActualWidth < 100 || ActualHeight < 90) return false;
        if (Environment.TickCount64 - _lastStarted < 500) return false;

        var (offPath, onPath) = ResolveReactionPaths(action);
        var onBmp = LoadBitmap(onPath);
        if (onBmp == null) return false;
        var offBmp = LoadBitmap(offPath) ?? onBmp;

        Rect bounds;
        try
        {
            bounds = anchor.TransformToVisual(this).TransformBounds(new Rect(0, 0, anchor.ActualWidth, anchor.ActualHeight));
        }
        catch
        {
            return false;
        }

        var x = Math.Clamp(bounds.X + bounds.Width * 0.5 - 44.0, 4.0, Math.Max(4.0, ActualWidth - 92.0));
        var y = bounds.Top >= 80.0 ? bounds.Top - 72.0 : bounds.Bottom + 8.0;
        if (y + 70.0 > ActualHeight) y = Math.Max(4.0, ActualHeight - 72.0);

        Clear();
        _anchor = anchor;
        _poseOffImg.Source = offBmp;
        _poseOnImg.Source = onBmp;
        SetLeft(_spriteHost, x);
        SetTop(_spriteHost, y);
        _spriteHost.Visibility = Visibility.Visible;
        _startTick = Environment.TickCount64;
        _lastStarted = _startTick;
        ApplyFrame(0.0);
        _animTimer.Start();
        return true;
    }

    public void Clear()
    {
        _animTimer.Stop();
        _anchor = null;
        _spriteHost.Visibility = Visibility.Collapsed;
    }

    private void OnAnimTick(object? sender, object e)
    {
        if (_anchor == null)
        {
            Clear();
            return;
        }
        var progress = (Environment.TickCount64 - _startTick) / DurationMs;
        if (progress >= 1.0)
        {
            Clear();
            return;
        }
        ApplyFrame(Math.Clamp(progress, 0.0, 1.0));
    }

    private void ApplyFrame(double progress)
    {
        var enter = Math.Min(1.0, progress / 0.20);
        var leave = Math.Clamp((1.0 - progress) / 0.30, 0.0, 1.0);
        var scale = 0.78 + 0.22 * (1.0 - Math.Pow(1.0 - enter, 3.0)) + 0.07 * Math.Sin(enter * Math.PI);
        var ty = 12.0 * (1.0 - enter) - 7.0 * (1.0 - leave);
        var pose = Math.Clamp((progress - 0.12) / 0.18, 0.0, 1.0);

        _spriteHost.Opacity = enter * leave;
        _spriteTransform.TranslateY = ty;
        _spriteTransform.ScaleX = scale;
        _spriteTransform.ScaleY = scale;
        _poseOffImg.Opacity = 1.0 - pose;
        _poseOnImg.Opacity = pose;
    }

    private static (string offPath, string onPath) ResolveReactionPaths(WinUiThemeReaction action)
    {
        var skinsRoot = Path.Combine(AppContext.BaseDirectory, "Assets", "Skins");
        if (WinUiThemeManager.IsHonkaiStarRail)
        {
            var dir = Path.Combine(skinsRoot, WinUiThemeManager.SkinHonkaiStarRail);
            return action switch
            {
                WinUiThemeReaction.Like => (Path.Combine(dir, "reaction_like_on.png"), Path.Combine(dir, "reaction_like_on.png")),
                WinUiThemeReaction.Favorite => (Path.Combine(dir, "reaction_favorite_on.png"), Path.Combine(dir, "reaction_favorite_on.png")),
                _ => (Path.Combine(dir, "reaction_coin_off.png"), Path.Combine(dir, "reaction_coin_on.png"))
            };
        }
        else
        {
            var dir = Path.Combine(skinsRoot, WinUiThemeManager.SkinStarParty);
            var key = action switch
            {
                WinUiThemeReaction.Like => "myself",
                WinUiThemeReaction.Favorite => "channel",
                _ => "main"
            };
            return (Path.Combine(dir, $"tail_icon_{key}.png"), Path.Combine(dir, $"tail_icon_selected_{key}.png"));
        }
    }

    private static BitmapImage? LoadBitmap(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        if (BitmapCache.TryGetValue(path, out var cached)) return cached;
        try
        {
            var bmp = new BitmapImage(new Uri(path)) { DecodePixelWidth = 176 };
            BitmapCache[path] = bmp;
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
