using System;
using System.Threading;
using System.Threading.Tasks;
using BiliTouch.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BiliTouch.WinUI.Services;

/// <summary>
/// 全局 ContentDialog 串行排队服务：
/// WinUI 3 同一个 XamlRoot 上同时只允许打开一个 ContentDialog，并发调用 ShowAsync() 会直接抛出 COMException 闪退。
/// 统一经本服务通过 SemaphoreSlim(1,1) 串行化，并做 XamlRoot 有效性与异常兜底。
/// </summary>
public static class WinUiDialogService
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<ContentDialogResult> ShowAsync(ContentDialog dialog, XamlRoot? xamlRoot = null)
    {
        if (dialog == null) return ContentDialogResult.None;
        if (xamlRoot != null) dialog.XamlRoot = xamlRoot;
        if (dialog.XamlRoot == null) return ContentDialogResult.None;

        await Gate.WaitAsync();
        try
        {
            if (dialog.XamlRoot == null || dialog.XamlRoot.Content == null)
                return ContentDialogResult.None;
            return await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            CoreHost.ReportError(ex);
            return ContentDialogResult.None;
        }
        finally
        {
            Gate.Release();
        }
    }
}
