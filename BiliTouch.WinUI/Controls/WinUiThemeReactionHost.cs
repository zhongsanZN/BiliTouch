using System;
using System.Collections.Generic;
using System.IO;
using BiliTouch.WinUI.Services;
using BiliTouch.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace BiliTouch.WinUI.Controls;

public enum WinUiThemeReaction { Like, Favorite, Coin }

/// <summary>默认主题在操作按钮旁播放表情。有装扮时只使用装扮自身的互动效果。</summary>
public sealed class WinUiThemeReactionHost : Canvas
{
    private readonly Grid _spriteHost;
    private readonly BrandMotion _motion = new();
    private BrandMark? _mark;
    private Viewbox? _markHost;
    private BrandClip _clip;
    internal BrandClip? ActiveClip => _mark?.Busy == true ? _clip : null;
    internal bool ShowingTen => ActiveClip == BrandClip.Ten;
    internal FrameworkElement? MarkHost => _markHost;
    private readonly Image _poseOffImg;
    private readonly Image _poseOnImg;
    private readonly CompositeTransform _spriteTransform;
    private Storyboard? _reaction;

    private static readonly Dictionary<string, BitmapImage> BitmapCache = new(StringComparer.OrdinalIgnoreCase);

    private FrameworkElement? _anchor;
    private long _lastStarted = long.MinValue / 2;
    private const double DurationMs = 740.0;

    public bool IsPlaying => _anchor != null || ActiveClip.HasValue;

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

    // 三连共用同一个按钮锚点。装扮始终使用自身互动效果，关闭装扮特效也不回落到默认角色。
    internal bool ShowTriple(FrameworkElement anchor)
    {
        if (!CoreSvc.Settings.SkinEffects || !BrandMark.CanAnimate) return false;
        if (WinUiThemeManager.IsSkinEnabled) return Show(WinUiThemeReaction.Like, anchor);
        return ShowDefault(BrandCue.Triple, anchor);
    }

    internal static bool DefaultEnabled => !WinUiThemeManager.IsSkinEnabled && CoreSvc.Settings.SkinEffects &&
        BrandMark.CanAnimate && CoreSvc.Settings.BrandMotionMode == BrandMode.Lively;

    private bool ShowDefault(BrandCue cue, FrameworkElement anchor)
    {
        if (!DefaultEnabled || !IsLoaded || !anchor.IsLoaded || anchor.ActualWidth <= 0 || anchor.ActualHeight <= 0 ||
            ActualWidth < 64 || ActualHeight < 64 || anchor.Visibility != Visibility.Visible) return false;
        Rect bounds;
        try { bounds = anchor.TransformToVisual(this).TransformBounds(new Rect(0, 0, anchor.ActualWidth, anchor.ActualHeight)); }
        catch { return false; }
        if (bounds.Bottom <= 0 || bounds.Top >= ActualHeight || bounds.Right <= 0 || bounds.Left >= ActualWidth) return false;
        if (_motion.Request(cue, CoreSvc.Settings.BrandMotionMode, GreetingPeriod.At(DateTime.Now),
            Environment.TickCount64, IsPlaying) is not { } clip) return false;

        Clear();
        _clip = clip;
        if (_markHost == null)
        {
            _mark = new BrandMark();
            _markHost = new Viewbox { Width = 56, Height = 56, Child = _mark, IsHitTestVisible = false };
            _mark.PlaybackChanged += playing => { if (!playing) _markHost.Visibility = Visibility.Collapsed; };
            _mark.Loaded += (_, _) => { if (_markHost.Visibility == Visibility.Visible && !_mark.Busy) _mark.Play(_clip); };
            Children.Add(_markHost);
        }
        SetLeft(_markHost, Math.Clamp(bounds.X + bounds.Width / 2 - 28, 4, ActualWidth - 60));
        SetTop(_markHost, anchor == this ? (ActualHeight - 56) / 2 :
            Math.Clamp(bounds.Top >= 64 ? bounds.Top - 62 : bounds.Bottom + 6, 4, ActualHeight - 60));
        _markHost.Visibility = Visibility.Visible;
        if (_mark!.IsLoaded && !_mark.Busy) _mark.Play(_clip);
        return true;
    }

    public bool Show(WinUiThemeReaction action, FrameworkElement anchor)
    {
        if (!WinUiThemeManager.IsSkinEnabled)
            return ShowDefault(action switch
            {
                WinUiThemeReaction.Like => BrandCue.Like,
                WinUiThemeReaction.Coin => BrandCue.Coin,
                _ => BrandCue.Record
            }, anchor);
        if (!WinUiThemeManager.IsStarParty && !WinUiThemeManager.IsHonkaiStarRail) return false;
        if (!CoreSvc.Settings.SkinEffects) return false;
        if (!IsLoaded || anchor == null || anchor.Visibility != Visibility.Visible) return false;
        if (ActualWidth < 100 || ActualHeight < (anchor == this ? 65 : 90)) return false;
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
        SetTop(_spriteHost, anchor == this ? (ActualHeight - 66) / 2 : y);
        _spriteHost.Visibility = Visibility.Visible;
        _lastStarted = Environment.TickCount64;
        _reaction ??= BuildReaction();
        _reaction.Begin();
        return true;
    }

    public void Clear()
    {
        _reaction?.Stop();
        _mark?.Reset();
        if (_markHost != null) _markHost.Visibility = Visibility.Collapsed;
        _anchor = null;
        _spriteHost.Visibility = Visibility.Collapsed;
    }

    // 只提交一次独立动画。平移、透明度和换帧保留原分段时间，缩放采样原回弹曲线。
    private Storyboard BuildReaction()
    {
        var board = new Storyboard { Duration = TimeSpan.FromMilliseconds(DurationMs) };
        void Track(DependencyObject target, string property, params (double At, double Value)[] frames)
        {
            var animation = new DoubleAnimationUsingKeyFrames { Duration = board.Duration };
            foreach (var (at, value) in frames)
                animation.KeyFrames.Add(new LinearDoubleKeyFrame
                {
                    KeyTime = TimeSpan.FromMilliseconds(at * DurationMs), Value = value
                });
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            board.Children.Add(animation);
        }
        Track(_spriteHost, "Opacity", (0, 0), (.20, 1), (.70, 1), (1, 0));
        Track(_spriteTransform, "TranslateY", (0, 12), (.20, 0), (.70, 0), (1, -7));
        Track(_poseOffImg, "Opacity", (0, 1), (.12, 1), (.30, 0));
        Track(_poseOnImg, "Opacity", (0, 0), (.12, 0), (.30, 1));
        var bounce = new (double, double)[25];
        for (int i = 0; i < bounce.Length; ++i)
        {
            double t = (double)i / (bounce.Length - 1);
            bounce[i] = (.20 * t, 1 - .22 * Math.Pow(1 - t, 3) + .07 * Math.Sin(t * Math.PI));
        }
        Track(_spriteTransform, "ScaleX", bounce);
        Track(_spriteTransform, "ScaleY", bounce);
        board.Completed += (_, _) => { if (_anchor != null) Clear(); };
        return board;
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
