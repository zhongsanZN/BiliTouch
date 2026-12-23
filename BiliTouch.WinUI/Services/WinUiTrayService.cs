using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using WinRT.Interop;
using BiliTouch.WinUI.AppWindows;
using BiliTouch.Services;

namespace BiliTouch.WinUI.Services;

/// <summary>
/// 纯 Win32 Shell_NotifyIconW 系统托盘服务（零外部依赖，1:1 支持「关闭时最小化到托盘」与「立即收进托盘」）：
/// - 使用完整标准 NOTIFYICONDATAW (V4) 结构，彻底避免残缺 cbSize 在部分 Win10/11 平板与 ARM64 Shell 下添加图标失败；
/// - 在 Win32 子类钩子底层兜底拦截 WM_CLOSE，并监听 TaskbarCreated 自动重建托盘图标；
/// - 隐藏前记录最大化状态，恢复时保持原有最大化/普通窗口形态不缩水。
/// </summary>
public sealed class WinUiTrayService : IDisposable
{
    private const uint WmDestroy = 0x0002;
    private const uint WmClose = 0x0010;
    private const uint WmAppTray = 0x8001;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const uint NimAdd = 0x00000000;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x0010;
    private const uint NimModify = 1, NimSetVersion = 4, NifShowTip = 0x80;
    private const uint WmContextMenu = 0x007B, NinSelect = 0x400, NinKeySelect = 0x401;
    private bool _v4;
    private int _iconPixels;
    private TrayMenuWindow? _menu;
    private DispatcherTimer? _retry;
    private int _attempts;
    internal int IconPixels => _iconPixels;
    internal bool Registered => _iconAdded;
    internal TrayMenuWindow? Menu => _menu;
    private const uint MfString = 0x0000;
    private const uint MfSeparator = 0x0800;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCmd = 0x0100;
    private const int SwHide = 0;
    private const int SwShowMaximized = 3;
    private const int SwShow = 5;
    private const int SwRestore = 9;
    private const nuint TraySubclassId = 0x4254_5452; // "BTTR"
    private const uint CmdShow = 1001;
    private const uint CmdExit = 1002;

    public static WinUiTrayService Instance { get; } = new();

    private Window? _window;
    private IntPtr _hwnd;
    private IntPtr _hIcon;
    private SubclassProc? _proc;
    private Func<bool>? _shouldMinimizeOnClose;
    private uint _taskbarCreatedMsg;
    private bool _iconAdded;
    private bool _exiting;
    private bool _wasMaximizedBeforeHide;

    public bool IsExiting => _exiting;

    public void Attach(Window window, Func<bool>? shouldMinimizeOnClose = null)
    {
        if (shouldMinimizeOnClose != null)
            _shouldMinimizeOnClose = shouldMinimizeOnClose;
        if (_window != null) return;
        _window = window;
        _hwnd = WindowNative.GetWindowHandle(window);
        if (_hwnd == IntPtr.Zero) return;

        _taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");
        _proc = SubclassWndProc;
        SetWindowSubclass(_hwnd, _proc, TraySubclassId, 0);

        EnsureTrayIcon();
    }

    public void MinimizeToTray()
    {
        if (_hwnd == IntPtr.Zero || _exiting) return;
        EnsureTrayIcon();
        if (!_iconAdded)
        {
            (_window as MainWindow)?.ShowToast("无法添加托盘图标，已保留主窗口");
            return;
        }
        if (_window?.AppWindow.IsVisible == true) _wasMaximizedBeforeHide = IsZoomed(_hwnd);
        try { _window?.AppWindow?.Hide(); } catch { }
        ShowWindow(_hwnd, SwHide);
    }

    public void RestoreFromTray()
    {
        if (_hwnd == IntPtr.Zero || _exiting) return;
        _menu?.Dismiss();
        bool maximize = _wasMaximizedBeforeHide && _window?.AppWindow.IsVisible == false;
        _wasMaximizedBeforeHide = false;
        try { _window?.AppWindow?.Show(); } catch { }
        if (IsIconic(_hwnd))
            ShowWindow(_hwnd, SwRestore);
        else if (maximize)
            ShowWindow(_hwnd, SwShowMaximized);
        else
            ShowWindow(_hwnd, SwShow);
        SetForegroundWindow(_hwnd);
        _window?.Activate();
    }

    public void RequestExit()
    {
        _exiting = true;
        var owner = _window;
        Dispose();
        try { owner?.Close(); } catch { }
        try { Application.Current.Exit(); } catch { }
    }

    private int TaskbarIconSize()
    {
        var bar = FindWindow("Shell_TrayWnd", null);
        uint dpi = GetDpiForWindow(bar != IntPtr.Zero ? bar : _hwnd);
        return Math.Clamp(GetSystemMetricsForDpi(49 /* SM_CXSMICON */, dpi > 0 ? dpi : 96), 16, 128);
    }

    private void EnsureTrayIcon(bool reload = false)
    {
        if (_hwnd == IntPtr.Zero || _exiting || (_iconAdded && !reload)) return;
        var size = TaskbarIconSize();
        var icon = _hIcon;
        if (_hIcon == IntPtr.Zero || _iconPixels != size)
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            icon = LoadImage(IntPtr.Zero, path, ImageIcon, size, size, LrLoadFromFile);
            if (icon == IntPtr.Zero) icon = _hIcon;
        }
        var nid = new NotifyIconData
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconData>(), hWnd = _hwnd, uID = 1,
            uFlags = NifMessage | NifIcon | NifTip | NifShowTip, uCallbackMessage = WmAppTray,
            hIcon = icon != IntPtr.Zero ? icon : LoadIcon(IntPtr.Zero, (IntPtr)32512),
            szTip = $"BiliTouch {App.VersionText}", szInfo = "", szInfoTitle = ""
        };
        if (Shell_NotifyIcon(_iconAdded ? NimModify : NimAdd, ref nid) || Shell_NotifyIcon(NimModify, ref nid))
        {
            if (icon != _hIcon)
            {
                if (_hIcon != IntPtr.Zero) DestroyIcon(_hIcon);
                _hIcon = icon;
                _iconPixels = size;
            }
            _iconAdded = true;
            _attempts = 0;
            _retry?.Stop();
            nid.uTimeoutOrVersion = 4;
            _v4 = Shell_NotifyIcon(NimSetVersion, ref nid);
            return;
        }

        if (icon != _hIcon && icon != IntPtr.Zero) DestroyIcon(icon);
        _iconAdded = false;
        if (++_attempts > 5)
        {
            _retry?.Stop();
            if (_window?.AppWindow.IsVisible == false) RestoreFromTray();
            return;
        }
        if (_retry == null)
        {
            _retry = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _retry.Tick += (_, _) => EnsureTrayIcon();
        }
        _retry.Start();
    }

    private void RemoveTrayIcon()
    {
        if (!_iconAdded || _hwnd == IntPtr.Zero) return;
        var nid = new NotifyIconData
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            hWnd = _hwnd,
            uID = 1,
            szTip = "",
            szInfo = "",
            szInfoTitle = ""
        };
        Shell_NotifyIcon(NimDelete, ref nid);
        _iconAdded = false;
    }

    private nint SubclassWndProc(IntPtr hwnd, uint msg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
    {
        if (msg == WmClose && !_exiting && _shouldMinimizeOnClose?.Invoke() == true)
        {
            MinimizeToTray();
            return 0;
        }
        if (msg is 0x02E0 or 0x007E or 0x001A) // DPI, display or system metrics
            _window?.DispatcherQueue.TryEnqueue(() => EnsureTrayIcon(reload: true));
        if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
        {
            _iconAdded = false;
            EnsureTrayIcon();
            return 0;
        }
        if (msg == WmAppTray)
        {
            var ev = (uint)((long)lParam & 0xFFFF);
            if (_v4 ? ev is NinSelect or NinKeySelect : ev is WmLButtonUp or WmLButtonDblClk)
            {
                RestoreFromTray();
                return 0;
            }
            if (ev == (_v4 ? WmContextMenu : WmRButtonUp))
            {
                int x = (short)(wParam & 0xffff);
                int y = (short)((wParam >> 16) & 0xffff);
                var keyboard = !_v4 || (x == -1 && y == -1);
                if (keyboard) { GetCursorPos(out var cursor); x = cursor.X; y = cursor.Y; }
                _window?.DispatcherQueue.TryEnqueue(() => OpenMenu(x, y, keyboard));
                return 0;
            }
        }
        else if (msg == WmDestroy)
        {
            RemoveTrayIcon();
            if (_proc != null) RemoveWindowSubclass(hwnd, _proc, TraySubclassId);
        }
        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    internal void AuditContextMenu(int x, int y)
    {
        if (!App.IsAutomatedMode || !_iconAdded) throw new InvalidOperationException();
        // 经过已注册的 HWND 回调验证鼠标右键路径，包含通知版本及坐标解析。
        SendMessage(_hwnd, WmAppTray, _v4 ? (nuint)(x | (y << 16)) : 1,
            (nint)(_v4 ? WmContextMenu | (1u << 16) : WmRButtonUp));
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(IntPtr hwnd, uint msg, nuint wParam, nint lParam);

    internal void OpenMenu(int x, int y, bool keyboard)
    {
        if (_exiting || _window is not MainWindow owner) return;
        try
        {
            _menu ??= new TrayMenuWindow();
            _menu.ShowAt(owner, x, y, keyboard);
            SetForegroundWindow(WindowNative.GetWindowHandle(_menu));
        }
        catch (Exception ex)
        {
            CoreHost.ReportError(ex);
            _menu?.Dismiss();
            ShowContextMenu();
        }
    }

    private void ShowContextMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            AppendMenu(menu, MfString, CmdShow, "打开 BiliTouch");
            AppendMenu(menu, MfSeparator, 0, null);
            AppendMenu(menu, MfString, CmdExit, "退出");

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd);
            var cmd = TrackPopupMenu(menu, TpmRightButton | TpmReturnCmd, pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
            if (cmd == CmdShow) RestoreFromTray();
            else if (cmd == CmdExit) RequestExit();
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    public void Dispose()
    {
        _retry?.Stop();
        _retry = null;
        _menu?.ShutDown();
        _menu = null;
        RemoveTrayIcon();
        if (_hwnd != IntPtr.Zero && _proc != null)
        {
            try { RemoveWindowSubclass(_hwnd, _proc, TraySubclassId); } catch { }
            _proc = null;
        }
        if (_hIcon != IntPtr.Zero)
        {
            try { DestroyIcon(_hIcon); } catch { }
            _hIcon = IntPtr.Zero;
        }
        _hwnd = IntPtr.Zero;
        _window = null;
        _shouldMinimizeOnClose = null;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string? windowName);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int metric, uint dpi);

    private delegate nint SubclassProc(IntPtr hWnd, uint uMsg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData);

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct { public int X, Y; }

    /// <summary>完整标准 Win32 NOTIFYICONDATAW (V4) 结构（64 位下 cbSize 固定为 976 字节）。</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, nuint uIdSubclass, nuint dwRefData);
    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, nuint uIdSubclass);
    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(IntPtr hWnd, uint uMsg, nuint wParam, nint lParam);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NotifyIconData lpData);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImage(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);
    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);
    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenu(IntPtr hMenu, uint uFlags, int x, int y, int nReserved, IntPtr hWnd, IntPtr prcRect);
    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PointStruct lpPoint);
}
