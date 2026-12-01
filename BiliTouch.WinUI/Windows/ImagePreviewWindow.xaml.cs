using System.Collections.Generic;
using BiliTouch.WinUI.Controls;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace BiliTouch.WinUI.AppWindows;

public sealed partial class ImagePreviewWindow : Window
{
    private readonly WinUiInlineImageGallery _gallery;

    public ImagePreviewWindow(IReadOnlyList<string> urls, int startIndex = 0)
    {
        InitializeComponent();
        WindowChromeHelper.ApplyInitialDipSizeAndCenter(this, 1020, 740);
        WinUiThemeManager.RegisterWindow(this);

        _gallery = new WinUiInlineImageGallery(showPopoutButton: false);
        _gallery.SetInline(false);
        _gallery.CloseRequested += () => { try { Close(); } catch { } };
        GalleryHost.Content = _gallery;
        _ = _gallery.OpenAsync(urls, startIndex);

        Closed += (_, _) => _gallery.Cancel();
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape) Close();
        else if (e.Key == VirtualKey.Left) _gallery.Move(-1);
        else if (e.Key == VirtualKey.Right) _gallery.Move(1);
    }
}
