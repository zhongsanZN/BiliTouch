using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;

namespace BiliTouch.WinUI.Helpers;

/// <summary>
/// 根治 Uno.UI.Runtime.X11 7.0.x 中多窗口 Fcitx5/IBus D-Bus IME 重复上屏（2x/4x/8x）与关子窗失效（0x）：
/// - Uno 的 X11InputMethodDetector.DetectedInputMethod 是进程级单例，但每个 Window 构造的
///   X11KeyboardInputSource 都会往该单例的 Commit / PreeditChanged / ForwardKey 挂回调且关窗不解绑；
/// - 若裁剪时直接丢弃非当前窗的委托，关闭子窗后会导致主窗回调丢失变为 0x；
/// - 本修复按 X11KeyboardInputSource 持久缓存各存活窗口的原始委托（并支持按方法反射重建），
///   每次激活/聚焦/关窗时动态切换为「仅当前唯一活跃存活窗口」的委托，关子窗瞬间恢复主窗 1x 订阅。
/// </summary>
internal static class X11ImeFix
{
    private sealed class HandlerBundle
    {
        public Delegate? Commit;
        public Delegate? PreeditChanged;
        public Delegate? ForwardKey;
    }

    private static readonly object Gate = new();
    private static bool _reflectionInitialized;
    private static bool _reflectionReady;

    private static PropertyInfo? _detectedImeProp;
    private static MethodInfo? _getHostFromWindowMethod;
    private static PropertyInfo? _hostClosedProp;
    private static MethodInfo? _hostGetKeyboardSourceMethod;
    private static FieldInfo? _kbSourceHostField;
    private static MethodInfo? _onCommitMethod;
    private static MethodInfo? _onPreeditMethod;
    private static MethodInfo? _onForwardKeyMethod;

    private static readonly Dictionary<object, HandlerBundle> KnownHandlers = new(ReferenceEqualityComparer.Instance);
    private static readonly List<WeakReference<Window>> TrackedWindows = new();
    private static WeakReference<Window>? _mainWindow;
    private static WeakReference<Window>? _activeWindow;

    public static void AttachWindow(Window window)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return;

        lock (Gate)
        {
            TrackedWindows.RemoveAll(r => !r.TryGetTarget(out _));
            var exists = false;
            foreach (var r in TrackedWindows)
            {
                if (r.TryGetTarget(out var w) && ReferenceEquals(w, window))
                {
                    exists = true;
                    break;
                }
            }
            if (!exists)
                TrackedWindows.Add(new WeakReference<Window>(window));
            if (string.Equals(window.GetType().Name, "MainWindow", StringComparison.Ordinal))
                _mainWindow = new WeakReference<Window>(window);
            _activeWindow = new WeakReference<Window>(window);
        }

        Sanitize(window, excludingWindow: null);

        // 覆盖 Uno 异步 DetectAsync 延迟完成的情况
        try { window.DispatcherQueue?.TryEnqueue(() => Sanitize(window, excludingWindow: null)); } catch { }
        _ = Task.Delay(250).ContinueWith(_ => Sanitize(null, excludingWindow: null), TaskScheduler.Default);

        window.Activated += (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated)
            {
                lock (Gate) _activeWindow = new WeakReference<Window>(window);
                Sanitize(window, excludingWindow: null);
            }
        };

        if (window.Content is FrameworkElement fe)
        {
            fe.Loaded += (_, _) => Sanitize(window, excludingWindow: null);
            fe.GotFocus += (_, _) =>
            {
                lock (Gate) _activeWindow = new WeakReference<Window>(window);
                Sanitize(window, excludingWindow: null);
            };
        }

        window.Closed += (_, _) =>
        {
            OnWindowClosed(window);
            // 某些情况下 Closed 事件先于 X11XamlRootHost.Close() 触发，稍后再校准一次
            _ = Task.Delay(150).ContinueWith(_ => Sanitize(null, excludingWindow: window), TaskScheduler.Default);
        };
    }

    private static void OnWindowClosed(Window closingWindow)
    {
        lock (Gate)
        {
            TrackedWindows.RemoveAll(r => !r.TryGetTarget(out var w) || ReferenceEquals(w, closingWindow));
            if (_activeWindow != null && _activeWindow.TryGetTarget(out var cur) && ReferenceEquals(cur, closingWindow))
                _activeWindow = null;
        }
        Sanitize(preferredWindow: null, excludingWindow: closingWindow);
    }

    public static void ShutdownCleanup()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return;
        lock (Gate)
        {
            KnownHandlers.Clear();
            TrackedWindows.Clear();
            _activeWindow = null;
            _mainWindow = null;
            if (!EnsureReflection()) return;
            try
            {
                var ime = _detectedImeProp!.GetValue(null);
                if (ime == null) return;
                ClearEventField(ime, "Commit");
                ClearEventField(ime, "PreeditChanged");
                ClearEventField(ime, "ForwardKey");
            }
            catch { }
        }
    }

    public static void Sanitize(Window? preferredWindow) => Sanitize(preferredWindow, excludingWindow: null);

    private static void Sanitize(Window? preferredWindow, Window? excludingWindow)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return;

        lock (Gate)
        {
            if (!EnsureReflection()) return;
            try
            {
                var ime = _detectedImeProp!.GetValue(null);
                if (ime == null) return;

                var commitField = FindBackingEventField(ime.GetType(), "Commit");
                var preeditField = FindBackingEventField(ime.GetType(), "PreeditChanged");
                var forwardField = FindBackingEventField(ime.GetType(), "ForwardKey");

                var excludedKb = TryGetKeyboardSourceForWindow(excludingWindow, ignoreClosed: true);
                if (excludedKb != null)
                    KnownHandlers.Remove(excludedKb);

                // 1. 先采集当前挂在单例事件上的所有存活 X11KeyboardInputSource 委托（绝不丢失其他存活窗口的委托）
                var nonKbCommit = HarvestEvent(ime, commitField, "Commit", excludedKb);
                var nonKbPreedit = HarvestEvent(ime, preeditField, "PreeditChanged", excludedKb);
                var nonKbForward = HarvestEvent(ime, forwardField, "ForwardKey", excludedKb);

                // 2. 清理已关闭 host 的缓存项
                var deadKeys = new List<object>();
                foreach (var kv in KnownHandlers)
                {
                    var host = _kbSourceHostField?.GetValue(kv.Key);
                    if (host == null || IsHostClosed(host) || ReferenceEquals(kv.Key, excludedKb))
                        deadKeys.Add(kv.Key);
                }
                foreach (var dk in deadKeys)
                    KnownHandlers.Remove(dk);

                // 3. 确定唯一目标存活窗口的 X11KeyboardInputSource（优先首选窗 -> 当前活跃窗 -> MainWindow -> 其他存活窗）
                var chosenKb = ResolveBestLiveKeyboardSource(preferredWindow, excludingWindow, excludedKb);
                if (chosenKb != null)
                {
                    var bundle = EnsureHandlersForKeyboardSource(chosenKb, commitField, preeditField, forwardField);
                    ApplySingleHandler(ime, commitField, bundle.Commit, nonKbCommit);
                    ApplySingleHandler(ime, preeditField, bundle.PreeditChanged, nonKbPreedit);
                    ApplySingleHandler(ime, forwardField, bundle.ForwardKey, nonKbForward);
                }
                else
                {
                    ApplySingleHandler(ime, commitField, null, nonKbCommit);
                    ApplySingleHandler(ime, preeditField, null, nonKbPreedit);
                    ApplySingleHandler(ime, forwardField, null, nonKbForward);
                }
            }
            catch { }
        }
    }

    private static object? ResolveBestLiveKeyboardSource(Window? preferredWindow, Window? excludingWindow, object? excludedKb)
    {
        bool IsUsable(object? kb)
        {
            if (kb == null || ReferenceEquals(kb, excludedKb)) return false;
            var host = _kbSourceHostField?.GetValue(kb);
            return host != null && !IsHostClosed(host);
        }

        if (preferredWindow != null && !ReferenceEquals(preferredWindow, excludingWindow))
        {
            var kb = TryGetKeyboardSourceForWindow(preferredWindow, ignoreClosed: false);
            if (IsUsable(kb)) return kb;
        }

        if (_activeWindow != null && _activeWindow.TryGetTarget(out var activeWin) && !ReferenceEquals(activeWin, excludingWindow))
        {
            var kb = TryGetKeyboardSourceForWindow(activeWin, ignoreClosed: false);
            if (IsUsable(kb)) return kb;
        }

        if (_mainWindow != null && _mainWindow.TryGetTarget(out var mainWin) && !ReferenceEquals(mainWin, excludingWindow))
        {
            var kb = TryGetKeyboardSourceForWindow(mainWin, ignoreClosed: false);
            if (IsUsable(kb)) return kb;
        }

        for (var i = TrackedWindows.Count - 1; i >= 0; i--)
        {
            if (!TrackedWindows[i].TryGetTarget(out var w))
            {
                TrackedWindows.RemoveAt(i);
                continue;
            }
            if (ReferenceEquals(w, excludingWindow)) continue;
            var kb = TryGetKeyboardSourceForWindow(w, ignoreClosed: false);
            if (IsUsable(kb)) return kb;
        }

        foreach (var kb in KnownHandlers.Keys)
        {
            if (IsUsable(kb)) return kb;
        }
        return null;
    }

    private static List<Delegate> HarvestEvent(object ime, FieldInfo? field, string eventName, object? excludedKb)
    {
        var others = new List<Delegate>();
        if (field == null) return others;
        if (field.GetValue(ime) is not Delegate current) return others;

        foreach (var d in current.GetInvocationList())
        {
            var target = d.Target;
            if (target != null && string.Equals(target.GetType().FullName, "Uno.UI.Runtime.X11.X11KeyboardInputSource", StringComparison.Ordinal))
            {
                if (ReferenceEquals(target, excludedKb)) continue;
                var host = _kbSourceHostField?.GetValue(target);
                if (host == null || IsHostClosed(host)) continue;

                if (!KnownHandlers.TryGetValue(target, out var bundle))
                {
                    bundle = new HandlerBundle();
                    KnownHandlers[target] = bundle;
                }
                switch (eventName)
                {
                    case "Commit": bundle.Commit ??= d; break;
                    case "PreeditChanged": bundle.PreeditChanged ??= d; break;
                    case "ForwardKey": bundle.ForwardKey ??= d; break;
                }
            }
            else
            {
                others.Add(d);
            }
        }
        return others;
    }

    private static HandlerBundle EnsureHandlersForKeyboardSource(
        object kbSource,
        FieldInfo? commitField,
        FieldInfo? preeditField,
        FieldInfo? forwardField)
    {
        if (!KnownHandlers.TryGetValue(kbSource, out var bundle))
        {
            bundle = new HandlerBundle();
            KnownHandlers[kbSource] = bundle;
        }

        if (bundle.Commit == null && commitField != null && _onCommitMethod != null)
            try { bundle.Commit = Delegate.CreateDelegate(commitField.FieldType, kbSource, _onCommitMethod); } catch { }

        if (bundle.PreeditChanged == null && preeditField != null && _onPreeditMethod != null)
            try { bundle.PreeditChanged = Delegate.CreateDelegate(preeditField.FieldType, kbSource, _onPreeditMethod); } catch { }

        if (bundle.ForwardKey == null && forwardField != null && _onForwardKeyMethod != null)
            try { bundle.ForwardKey = Delegate.CreateDelegate(forwardField.FieldType, kbSource, _onForwardKeyMethod); } catch { }

        return bundle;
    }

    private static void ApplySingleHandler(object ime, FieldInfo? field, Delegate? chosen, List<Delegate> others)
    {
        if (field == null) return;
        Delegate? rebuilt = chosen;
        foreach (var other in others)
            rebuilt = Delegate.Combine(rebuilt, other);
        field.SetValue(ime, rebuilt);
    }

    private static bool EnsureReflection()
    {
        if (_reflectionInitialized) return _reflectionReady;
        _reflectionInitialized = true;

        try
        {
            Assembly? x11Asm = null;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (string.Equals(asm.GetName().Name, "Uno.UI.Runtime.X11", StringComparison.Ordinal))
                {
                    x11Asm = asm;
                    break;
                }
            }
            if (x11Asm == null)
            {
                _reflectionInitialized = false;
                return false;
            }

            const BindingFlags anyFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            var detectorType = x11Asm.GetType("Uno.UI.Runtime.X11.X11InputMethodDetector");
            var hostType = x11Asm.GetType("Uno.UI.Runtime.X11.X11XamlRootHost");
            var kbType = x11Asm.GetType("Uno.UI.Runtime.X11.X11KeyboardInputSource");

            _detectedImeProp = detectorType?.GetProperty("DetectedInputMethod", anyFlags);
            _getHostFromWindowMethod = hostType?.GetMethod("GetHostFromWindow", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            _hostClosedProp = hostType?.GetProperty("Closed", anyFlags);
            _hostGetKeyboardSourceMethod = hostType?.GetMethod("GetKeyboardSource", anyFlags);
            _kbSourceHostField = kbType?.GetField("_host", anyFlags);
            _onCommitMethod = kbType?.GetMethod("OnDBusImeCommit", anyFlags);
            _onPreeditMethod = kbType?.GetMethod("OnDBusImePreeditChanged", anyFlags);
            _onForwardKeyMethod = kbType?.GetMethod("OnDBusImeForwardKey", anyFlags);

            _reflectionReady = _detectedImeProp != null && _hostClosedProp != null && _kbSourceHostField != null;
            return _reflectionReady;
        }
        catch
        {
            return false;
        }
    }

    private static object? TryGetKeyboardSourceForWindow(Window? window, bool ignoreClosed)
    {
        if (window == null || _getHostFromWindowMethod == null || _hostGetKeyboardSourceMethod == null)
            return null;
        try
        {
            var host = _getHostFromWindowMethod.Invoke(null, [window]);
            if (host == null) return null;
            if (!ignoreClosed && IsHostClosed(host)) return null;
            return _hostGetKeyboardSourceMethod.Invoke(host, null);
        }
        catch { return null; }
    }

    private static bool IsHostClosed(object host)
    {
        try
        {
            if (_hostClosedProp?.GetValue(host) is Task t)
                return t.IsCompleted;
        }
        catch { }
        return false;
    }

    private static FieldInfo? FindBackingEventField(Type type, string fieldName)
    {
        for (var cur = type; cur != null; cur = cur.BaseType)
        {
            var f = cur.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (f != null) return f;
        }
        return null;
    }

    private static void ClearEventField(object ime, string eventName)
    {
        var field = FindBackingEventField(ime.GetType(), eventName);
        field?.SetValue(ime, null);
    }
}
