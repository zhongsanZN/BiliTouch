using BiliTouch.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace BiliTouch.WinUI.Controls;

/// <summary>侧栏使用独立的待机层。按钮反馈只创建短动作，结束时保持透明。</summary>
public sealed class BrandMark : Grid
{
    private const int Columns = 8, Cell = 44, FrameMs = 30;
    private static readonly SolidColorBrush Pink = new(Windows.UI.Color.FromArgb(255, 250, 113, 151));
    private Canvas? _portrait;
    private Storyboard? _rest;
    private TranslateTransform? _face;
    internal BrandClip? PeriodClip { get; private set; }
    internal bool Resting => _rest != null;
    internal BrandClip? Current { get; private set; }
    private BrandClip? _held; // 当前上下文，不是播放队列。短反馈结束时重新读取它。
    internal bool Looping { get; private set; }
    internal int PlaybackStarts { get; private set; }
    private Grid? _layer, _retiring;
    private Canvas? _viewport;
    private TranslateTransform? _offset;
    private Storyboard? _story;
    private readonly DispatcherTimer _timeout = new();
    internal bool Busy => _layer != null;
    internal bool Running => _story != null;
    internal event Action<bool>? PlaybackChanged;
    internal static bool CanAnimate => SystemSettings.AnimationsEnabled;
    private static readonly Windows.UI.ViewManagement.UISettings SystemSettings = new();

    public BrandMark()
    {
        Width = Height = 42;
        CornerRadius = new(12);
        Unloaded += (_, _) => { Reset(); SetResting(false); };
        Loaded += (_, _) => { if (!Busy && _held is { } clip) Start(clip, true); };
        _timeout.Tick += (_, _) => Finish();
    }

    private BrandMode? _mode;

    internal void SetMode(BrandMode mode, bool visible)
    {
        if (_mode != mode)
        {
            Reset();
            _mode = mode;
            if (mode == BrandMode.Static)
            {
                SetResting(false);
                Children.Clear();
                _portrait = null;
                _face = null;
                PeriodClip = null;
                Background = new ImageBrush
                {
                    ImageSource = new BitmapImage(new Uri("ms-appx:///Assets/app.png")),
                    Stretch = Stretch.UniformToFill
                };
            }
            else Background = null;
        }
        if (mode != BrandMode.Static) SetPeriod(GreetingPeriod.At(DateTime.Now).Clip, visible);
    }

    private void SetPeriod(BrandClip clip, bool animate)
    {
        if (PeriodClip != clip)
        {
            SetResting(false);
            var previous = _portrait;
            int still = Describe(clip).Frames / 2;
            _face = new TranslateTransform { X = -(still % Columns) * Cell, Y = -(still / Columns) * Cell };
            var next = CreateViewport(clip, _face, true, out var image);
            _portrait = next;
            PeriodClip = clip;
            Children.Insert(0, next);
            if (previous != null)
            {
                // 下一张图集解码完成前保留上一时段画面，避免切换时露底。
                if (Children.Count > 2 && Children[2] is Canvas) Children.RemoveAt(2);
                image.ImageOpened += (_, _) => { if (Children.Contains(previous)) Children.Remove(previous); };
                image.ImageFailed += (_, _) =>
                {
                    if (_portrait != next) return;
                    Children.Remove(next);
                    _portrait = previous;
                    PeriodClip = null;
                };
            }
            image.Source = Sheet(clip);
        }
        SetResting(animate);
    }

    internal void SetResting(bool enabled)
    {
        if (!enabled || !CanAnimate || !IsLoaded)
        {
            _rest?.Stop();
            _rest = null;
            return;
        }
        if (_rest != null || PeriodClip is not { } clip || _face == null) return;
        int frames = Describe(clip).Frames;
        var board = new Storyboard
        {
            RepeatBehavior = RepeatBehavior.Forever,
            Duration = TimeSpan.FromMilliseconds(frames * FrameMs)
        };
        AddFrames(board, _face, frames, 1);
        board.Begin();
        _rest = board;
    }

    // 常驻和短动作共用 GIF 的完整帧序列。循环只重复时间轴，不重新读图或淡出。
    private static void AddFrames(Storyboard board, TranslateTransform offset, int frames, int repeats)
    {
        int duration = frames * repeats * FrameMs;
        void Axis(string property, Func<int, int> value)
        {
            var track = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(duration) };
            int? last = null;
            for (int i = 0; i < frames * repeats; ++i)
            {
                var v = -Cell * value(i % frames);
                if (last == v) continue;
                last = v;
                track.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(i * FrameMs), Value = v });
            }
            Storyboard.SetTarget(track, offset);
            Storyboard.SetTargetProperty(track, property);
            board.Children.Add(track);
        }
        Axis("X", i => i % Columns);
        Axis("Y", i => i / Columns);
    }

    private static BitmapImage Sheet(BrandClip clip) =>
        new(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "BrandMotion", clip + ".png")));

    private static Canvas CreateViewport(BrandClip clip, TranslateTransform offset, bool opaque, out Image image)
    {
        var viewport = new Canvas
        {
            Width = 42, Height = 42,
            Clip = new RectangleGeometry { Rect = new Rect(0, 0, 42.5, 42.5) },
            Background = opaque ? Pink : null,
            IsHitTestVisible = false
        };
        image = new Image
        {
            Width = Columns * Cell, Height = ((Describe(clip).Frames + Columns - 1) / Columns) * Cell,
            Stretch = Stretch.Fill, RenderTransform = offset
        };
        // 侧栏外层负责圆角裁切。四边多画 1 DIP，避免 225% 缩放时露出粉边。
        Canvas.SetLeft(image, -1);
        Canvas.SetTop(image, -1);
        viewport.Children.Add(image);
        return viewport;
    }

    internal static (int Frames, int Repeats, string Name) Describe(BrandClip clip) => clip switch
    {
        BrandClip.Peek   => (43, 1, "探头"),
        BrandClip.Pat    => (21, 2, "摸头"),
        BrandClip.Shy    => (32, 1, "害羞"),
        BrandClip.Mute   => (32, 1, "静音"),
        BrandClip.Record => (32, 1, "记录"),
        BrandClip.Like   => (32, 1, "点赞"),
        BrandClip.Dislike => (32, 1, "反向点赞"),
        BrandClip.Money  => (32, 1, "钱"),
        BrandClip.Ten    => (66, 1, "十分"),
        BrandClip.Arrive => (69, 1, "到达"),
        BrandClip.Lunch  => (21, 2, "开饭"),
        BrandClip.Drink  => (21, 2, "喝饮料"),
        BrandClip.Rose   => (43, 1, "玫瑰"),
        BrandClip.Smile  => (32, 1, "笑"),
        BrandClip.Sweat  => (43, 1, "汗"),
        BrandClip.Cheer  => (32, 2, "荧光棒"),
        BrandClip.Sleep  => (88, 1, "打瞌睡"),
        BrandClip.Typing => (32, 1, "打字"),
        _ => throw new ArgumentOutOfRangeException(nameof(clip))
    };

    internal void Reset()
    {
        _held = null;
        ClearLayer(true);
    }

    internal void SetHeld(BrandClip? desired)
    {
        if (!CanAnimate) desired = null;
        if (_held == desired) return;
        _held = desired;
        if (Busy && !Looping) return; // 即时操作优先；结束时重新判断域
        if (desired is { } clip && IsLoaded) Start(clip, true);
        else ClearLayer(true);
    }

    private void Finish()
    {
        if (!Looping && _held is { } clip && IsLoaded && CanAnimate) Start(clip, true);
        else ClearLayer(true);
    }

    private void ClearLayer(bool notify)
    {
        Looping = false;
        Current = null;
        if (_portrait != null) _portrait.Opacity = 1;
        _timeout.Stop();
        // 下一图集解码前保住上一帧；切动作不闪回时段立绘。快速连续切换也只留一层。
        bool freeze = !notify && _layer != null && _story != null && _viewport != null && _offset != null;
        double x = _offset?.X ?? 0, y = _offset?.Y ?? 0, alpha = _viewport?.Opacity ?? 0;
        if (_story != null)
        {
            _story.Stop();
            _story = null;
        }
        if (notify || freeze) DropRetiring();
        if (_layer == null) return;
        if (freeze)
        {
            _offset!.X = x; _offset.Y = y; _viewport!.Opacity = alpha;
            _retiring = _layer;
        }
        else Children.Remove(_layer);
        _viewport = null; _offset = null;
        _layer = null;
        if (notify) PlaybackChanged?.Invoke(false);
    }

    private void DropRetiring()
    {
        if (_retiring != null) Children.Remove(_retiring);
        _retiring = null;
    }

    internal void Play(BrandClip clip) => Start(clip, false);

    private void Start(BrandClip clip, bool loop)
    {
        ClearLayer(false);
        if (!IsLoaded || !CanAnimate) { DropRetiring(); return; }
        Looping = loop;
        PlaybackStarts++;
        Current = clip;
        var board = new Storyboard();
        var offset = new TranslateTransform();
        var viewport = CreateViewport(clip, offset, _portrait != null, out var sheet);
        _viewport = viewport; _offset = offset;
        viewport.Opacity = 0;
        var layer = new Grid { CornerRadius = CornerRadius, IsHitTestVisible = false };
        layer.Children.Add(viewport);
        _layer = layer;
        Children.Add(layer);
        _timeout.Interval = TimeSpan.FromSeconds(6);
        _timeout.Start();
        try
        {
            var (frames, repeats, _) = Describe(clip);
            if (loop) repeats = 1;
            int duration = frames * repeats * FrameMs;
            if (clip == BrandClip.Peek)
            {
                if (_portrait != null) _portrait.Opacity = 0;
                viewport.Children.Add(new Image
                {
                    Source = new BitmapImage(new Uri("ms-appx:///Assets/app.png")), Width = 42, Height = 42,
                    Clip = new RectangleGeometry { Rect = new Rect(0, 0, 10.7, 34) }
                });
            }
            AddFrames(board, offset, frames, repeats);
            if (loop)
            {
                board.Duration = TimeSpan.FromMilliseconds(duration);
                board.RepeatBehavior = RepeatBehavior.Forever;
            }
            else
            {
                var fade = new DoubleAnimationUsingKeyFrames();
                void Alpha(int ms, double value) => fade.KeyFrames.Add(new LinearDoubleKeyFrame
                    { KeyTime = TimeSpan.FromMilliseconds(ms), Value = value });
                Alpha(0, clip == BrandClip.Peek || _retiring != null ? 1 : 0);
                Alpha(110, 1);
                Alpha(duration - 110, 1);
                Alpha(duration + 50, _portrait != null || _held != null ? 1 : 0);
                Storyboard.SetTarget(fade, viewport);
                Storyboard.SetTargetProperty(fade, "Opacity");
                board.Children.Add(fade);
            }
            sheet.ImageFailed += (_, _) => { if (_layer == layer) Reset(); };
            sheet.ImageOpened += (_, _) =>
            {
                if (_layer != layer || _story != null) return;
                _story = board;
                if (!loop) board.Completed += (_, _) => { if (_story == board) Finish(); };
                try
                {
                    if (loop) { _timeout.Stop(); viewport.Opacity = 1; }
                    board.Begin();
                    DropRetiring();
                    if (_portrait != null) _portrait.Opacity = 1;
                    PlaybackChanged?.Invoke(true);
                }
                catch (Exception ex) { Reset(); CoreHost.ReportError(ex); }
            };
            sheet.Source = Sheet(clip);
        }
        catch (Exception ex) { Reset(); CoreHost.ReportError(ex); }
    }
}
