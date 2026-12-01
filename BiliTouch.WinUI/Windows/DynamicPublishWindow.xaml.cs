using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.Services;
using BiliTouch.WinUI.Controls;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Services;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;

namespace BiliTouch.WinUI.AppWindows;

public sealed partial class DynamicPublishWindow : Window
{
    private const int MaxImages = 9;
    private static readonly string[] QuickEmotes =
        ["[doge]", "[滑稽]", "[妙啊]", "[吃瓜]", "[点赞]", "[打call]", "[笑哭]", "[星星眼]", "[思考]"];

    private sealed class PendingImage
    {
        public string LocalPath { get; init; } = "";
        public bool Uploading { get; set; }
        public bool Failed { get; set; }
        public string Error { get; set; } = "";
        public DynamicImageUpload? Uploaded { get; set; }
    }

    private readonly List<PendingImage> _images = new();
    private Flyout? _emoteFlyout;
    private EmotePickerControl? _emotePicker;
    private bool _publishing;
    private bool _closed;

    public UIElement AuditRoot => RootGrid;
    public event Action? Published;

    public DynamicPublishWindow(string? draftText = null)
    {
        InitializeComponent();
        WindowChromeHelper.ConfigureCustomFramelessChrome(this);
        WinUiThemeManager.RegisterWindow(this);
        WindowChromeHelper.SetImmersiveDarkMode(this, WinUiThemeManager.IsDark);
        WinButtons.AttachWindow(this);
        WindowChromeHelper.ApplyInitialDipSizeAndCenter(this, 640, 480);
        WindowChromeHelper.SetMinDipSize(this, 480, 360);

        if (AppWindow != null)
        {
            var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            if (File.Exists(icon)) AppWindow.SetIcon(icon);
        }

        if (!string.IsNullOrEmpty(draftText))
        {
            ContentBox.Text = draftText;
            CharCountText.Text = $"{ContentBox.Text.Length} / 1000";
        }

        foreach (var em in QuickEmotes)
        {
            var token = em;
            var btn = new Button
            {
                Content = token,
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 12,
                Style = Application.Current.Resources["BiliSubtleButtonStyle"] as Style
            };
            btn.Click += (_, _) => InsertTextAtCaret(token);
            EmoteBar.Children.Add(btn);
        }

        WinUiThemeManager.ThemeChanged += OnThemeChanged;
        Closed += (_, _) =>
        {
            _closed = true;
            WinUiThemeManager.ThemeChanged -= OnThemeChanged;
        };
    }

    private void InsertTextAtCaret(string text)
    {
        var cur = ContentBox.Text ?? "";
        var pos = Math.Clamp(ContentBox.SelectionStart, 0, cur.Length);
        var len = Math.Clamp(ContentBox.SelectionLength, 0, cur.Length - pos);
        ContentBox.Text = cur.Remove(pos, len).Insert(pos, text);
        ContentBox.SelectionStart = pos + text.Length;
        ContentBox.Focus(FocusState.Programmatic);
    }

    private void OnThemeChanged() => WindowChromeHelper.SetImmersiveDarkMode(this, WinUiThemeManager.IsDark);

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        WindowChromeHelper.UpdateCaptionDragRectangles(this, RootGrid, 44, WinButtons);
    }

    private void OnContentChanged(object sender, TextChangedEventArgs e)
    {
        CharCountText.Text = $"{ContentBox.Text.Length} / 1000";
        UpdatePublishState();
    }

    private void OnContentKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
            if (ctrl)
            {
                e.Handled = true;
                OnPublishClick(sender, e);
            }
        }
        else if (e.Key == VirtualKey.Escape && !_publishing)
        {
            e.Handled = true;
            Close();
        }
    }

    private void OnEmotePickerClick(object sender, RoutedEventArgs e)
    {
        if (_emoteFlyout == null)
        {
            _emotePicker = new EmotePickerControl();
            _emotePicker.EmoteSelected += emote =>
            {
                if (!string.IsNullOrEmpty(emote.Text))
                    InsertTextAtCaret(emote.Text);
                _emoteFlyout?.Hide();
            };
            _emoteFlyout = new Flyout { Content = _emotePicker };
        }
        _emoteFlyout.ShowAt(BtnEmotePicker);
        _ = _emotePicker?.EnsureLoadedAsync();
    }

    private async void OnAddImagesClick(object sender, RoutedEventArgs e)
    {
        if (!CoreSvc.Session.HasLogin)
        {
            StatusText.Text = "上传配图需要先登录账号";
            return;
        }
        var remaining = MaxImages - _images.Count;
        if (remaining <= 0)
        {
            StatusText.Text = $"最多可添加 {MaxImages} 张图片";
            return;
        }

        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
            foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp" })
                picker.FileTypeFilter.Add(ext);
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var files = await picker.PickMultipleFilesAsync();
            if (files == null || files.Count == 0) return;

            var chosen = files.Take(remaining).ToList();
            if (files.Count > remaining)
                StatusText.Text = $"最多 {MaxImages} 张，已忽略多余的 {files.Count - remaining} 张";

            var newlyAdded = new List<PendingImage>();
            foreach (var f in chosen)
            {
                var item = new PendingImage { LocalPath = f.Path, Uploading = true };
                _images.Add(item);
                newlyAdded.Add(item);
            }
            RebuildImageStrip();

            foreach (var item in newlyAdded)
            {
                if (_closed || !_images.Contains(item)) continue;
                await UploadImageItemAsync(item);
            }
        }
        catch (Exception ex)
        {
            if (!_closed) StatusText.Text = "选择图片失败：" + ex.Message;
        }
    }

    private async Task UploadImageItemAsync(PendingImage item)
    {
        if (_closed || !_images.Contains(item) || (item.Uploading && item.Uploaded == null && !item.Failed && !string.IsNullOrEmpty(item.Error)))
            return;
        item.Uploading = true;
        item.Failed = false;
        item.Error = "";
        RebuildImageStrip();

        try
        {
            var (ok, err, uploaded) = await CoreSvc.Api.UploadDynamicImageAsync(item.LocalPath);
            if (_closed || !_images.Contains(item)) return;
            item.Uploading = false;
            if (ok && uploaded != null)
            {
                item.Uploaded = uploaded;
                item.Failed = false;
                StatusText.Text = "";
            }
            else
            {
                item.Failed = true;
                item.Error = err ?? "上传失败";
                StatusText.Text = $"图片上传失败：{item.Error}（点击缩略图可重试）";
            }
            RebuildImageStrip();
        }
        catch (Exception ex)
        {
            item.Uploading = false;
            item.Failed = true;
            item.Error = ex.Message;
            if (!_closed && _images.Contains(item))
            {
                StatusText.Text = $"图片上传失败：{ex.Message}";
                RebuildImageStrip();
            }
        }
    }

    private void RebuildImageStrip()
    {
        AddImagesLabel.Text = $"图片 {_images.Count}/{MaxImages}";
        BtnAddImages.IsEnabled = !_publishing && _images.Count < MaxImages;
        ImageStripScroll.Visibility = _images.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ImageStripPanel.Children.Clear();

        foreach (var item in _images)
        {
            var imgItem = item;
            var grid = new Grid { Width = 86, Height = 86 };
            var img = new Image { Stretch = Stretch.UniformToFill };
            try
            {
                var bi = new BitmapImage { DecodePixelWidth = 180 };
                bi.UriSource = new Uri(imgItem.LocalPath);
                img.Source = bi;
            }
            catch { }
            grid.Children.Add(img);

            if (imgItem.Uploading || imgItem.Failed)
            {
                var overlay = new Border
                {
                    Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xB8, 0, 0, 0)),
                    Child = new TextBlock
                    {
                        Text = imgItem.Uploading ? "上传中…" : "失败\n点此重试",
                        FontSize = 11,
                        TextAlignment = TextAlignment.Center,
                        Foreground = new SolidColorBrush(Colors.White),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                if (imgItem.Failed)
                {
                    overlay.Tapped += (_, e) =>
                    {
                        e.Handled = true;
                        if (imgItem.Uploading) return;
                        _ = UploadImageItemAsync(imgItem);
                    };
                }
                grid.Children.Add(overlay);
            }

            var removeBtn = new Button
            {
                Content = "×",
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                FontSize = 12,
                CornerRadius = new CornerRadius(11),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 4, 4, 0),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xCC, 0x1A, 0x1A, 0x1A)),
                Foreground = new SolidColorBrush(Colors.White),
                BorderThickness = new Thickness(0)
            };
            removeBtn.Click += (_, _) =>
            {
                _images.Remove(imgItem);
                RebuildImageStrip();
            };
            grid.Children.Add(removeBtn);

            ImageStripPanel.Children.Add(new Border
            {
                Width = 86,
                Height = 86,
                CornerRadius = new CornerRadius(8),
                BorderBrush = Application.Current.Resources["BiliCardBorderBrush"] as Brush,
                BorderThickness = new Thickness(1),
                Background = Application.Current.Resources["BiliPlaceholderBrush"] as Brush,
                Child = grid
            });
        }

        UpdatePublishState();
    }

    private void UpdatePublishState()
    {
        var anyUploading = _images.Any(x => x.Uploading);
        var hasContent = !string.IsNullOrWhiteSpace(ContentBox.Text) || _images.Any(x => x.Uploaded != null);
        BtnPublish.IsEnabled = !_publishing && !anyUploading && hasContent;
    }

    private async void OnPublishClick(object sender, RoutedEventArgs e)
    {
        if (_publishing) return;
        var txt = ContentBox.Text.Trim();
        var uploaded = _images.Where(x => x.Uploaded != null).Select(x => x.Uploaded!).ToList();

        if (_images.Any(x => x.Uploading))
        {
            StatusText.Text = "请等待图片上传完成";
            return;
        }
        if (_images.Any(x => x.Failed))
        {
            StatusText.Text = "有图片上传失败，请先点击重试或移除后再发布";
            return;
        }
        if (string.IsNullOrEmpty(txt) && uploaded.Count == 0)
        {
            StatusText.Text = "请输入动态正文或添加至少一张图片";
            return;
        }
        if (!CoreSvc.Session.HasLogin)
        {
            StatusText.Text = "请先登录账号";
            return;
        }

        _publishing = true;
        UpdatePublishState();
        StatusText.Text = "正在发布…";
        try
        {
            var res = await CoreSvc.Api.CreateDynamicAsync(txt, uploaded.Count > 0 ? uploaded : null);
            if (_closed) return;
            if (res.ok)
            {
                AppShell.ShowToast("动态发布成功！");
                Published?.Invoke();
                Close();
            }
            else
            {
                StatusText.Text = $"发布失败：{res.err}";
            }
        }
        catch (Exception ex)
        {
            CoreHost.ReportError(ex);
            if (!_closed) StatusText.Text = $"发布异常：{ex.Message}";
        }
        finally
        {
            _publishing = false;
            if (!_closed) UpdatePublishState();
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();
}
