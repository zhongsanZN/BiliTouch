using System;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using BiliTouch.Helpers;
using BiliTouch.Services;

namespace BiliTouch;

internal sealed class WpfUiDispatcher : IUiDispatcher
{
    private readonly Dispatcher? _fixed;

    public WpfUiDispatcher(Dispatcher? dispatcher = null) => _fixed = dispatcher;

    private Dispatcher? Current => _fixed ?? Application.Current?.Dispatcher;

    public bool CheckAccess() => Current is not { } d || d.CheckAccess();

    public bool IsShuttingDown => Current is { } d && (d.HasShutdownStarted || d.HasShutdownFinished);

    public void BeginInvoke(Action action)
    {
        var d = Current;
        if (d == null)
        {
            action();
            return;
        }
        d.BeginInvoke(action);
    }
}

internal static class WpfCoreBridge
{
    [ModuleInitializer]
    internal static void RegisterDefaults()
    {
        CoreHost.UiDispatcher ??= new WpfUiDispatcher();
        CoreHost.IsKnownSkinId = static id => !string.IsNullOrEmpty(id) && SkinService.IsKnown(id);
        CoreHost.NormalizeFontId = AppTypography.Normalize;
        CoreHost.ApplyFontId = AppTypography.Apply;
        CoreHost.ApplyCardColumns = CardWall.SetFixedColumns;
        CoreHost.ApplyUiScalePercent = UiScale.SetPercent;
        CoreHost.ErrorReporter = App.ReportError;
    }
}
