using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using SkiaSharp;
using Tmds.DBus.Protocol;

namespace BiliTouch.WinUI.Services;

/// <summary>
/// 原生 KDE / FreeDesktop StatusNotifierItem (SNI) + com.canonical.dbusmenu 系统托盘服务：
/// - 基于 Uno 已携带的 Tmds.DBus.Protocol 直连会话总线，零额外外部依赖；
/// - 将 Assets/app.png 用 SkiaSharp 解码为 SNI 标准 ARGB32 网络字节序像素（32x32 + 64x64）；
/// - 支持左键 Activate 恢复/置顶主窗，以及右键菜单（显示 BiliTouch / 退出 BiliTouch）；
/// - 独立 DBusConnection（不挂载 UI SynchronizationContext），退出时安全释放，绝不触发 TaskCanceledException。
/// </summary>
internal sealed class LinuxTrayService : IDisposable
{
    private const string SniObjectPath = "/StatusNotifierItem";
    private const string MenuObjectPath = "/MenuBar";
    private const string SniInterface = "org.kde.StatusNotifierItem";
    private const string MenuInterface = "com.canonical.dbusmenu";
    private const string PropsInterface = "org.freedesktop.DBus.Properties";
    private const string WatcherBusName = "org.kde.StatusNotifierWatcher";
    private const string WatcherPath = "/StatusNotifierWatcher";

    private readonly Action _onRestore;
    private readonly Action _onExit;
    private readonly string _serviceName;
    private readonly List<(int W, int H, byte[] Argb)> _iconPixmaps;

    private DBusConnection? _connection;
    private volatile bool _isRegistered;
    private volatile bool _disposed;
    private int _started;

    public bool IsRegistered => _isRegistered && !_disposed;

    public LinuxTrayService(Action onRestore, Action onExit)
    {
        _onRestore = onRestore;
        _onExit = onExit;
        _serviceName = $"org.kde.StatusNotifierItem-{Environment.ProcessId}-1";
        _iconPixmaps = LoadAppIconPixmaps();
    }

    public void StartAsync()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return;
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        _ = Task.Run(ConnectAndRegisterAsync);
    }

    private async Task ConnectAndRegisterAsync()
    {
        try
        {
            var addr = DBusAddress.Session;
            if (string.IsNullOrWhiteSpace(addr)) return;

            var conn = new DBusConnection(addr);
            await conn.ConnectAsync().ConfigureAwait(false);
            if (_disposed) { conn.Dispose(); return; }

            conn.AddMethodHandler(new SniMethodHandler(this));
            conn.AddMethodHandler(new MenuMethodHandler(this));

            var acquired = await conn.TryRequestNameAsync(_serviceName, RequestNameOptions.Default).ConfigureAwait(false);
            if (!acquired || _disposed)
            {
                conn.Dispose();
                return;
            }

            _connection = conn;

            // 向 org.kde.StatusNotifierWatcher 注册托盘项（在 await 前结束 MessageWriter 生命周期）
            var regMsg = BuildRegisterMessage(conn, _serviceName);
            await conn.CallMethodAsync(regMsg).ConfigureAwait(false);

            _isRegistered = true;
        }
        catch
        {
            _isRegistered = false;
        }
    }

    private static MessageBuffer BuildRegisterMessage(DBusConnection conn, string serviceName)
    {
        var writer = conn.GetMessageWriter();
        try
        {
            writer.WriteMethodCallHeader(
                destination: WatcherBusName,
                path: WatcherPath,
                @interface: WatcherBusName,
                member: "RegisterStatusNotifierItem",
                signature: "s");
            writer.WriteString(serviceName);
            return writer.CreateMessage();
        }
        finally
        {
            writer.Dispose();
        }
    }

    private static List<(int W, int H, byte[] Argb)> LoadAppIconPixmaps()
    {
        var result = new List<(int, int, byte[])>();
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "app.png");
            if (!File.Exists(path)) return result;
            using var src = SKBitmap.Decode(path);
            if (src == null || src.Width <= 0 || src.Height <= 0) return result;

            foreach (var sz in new[] { 32, 64 })
            {
                var info = new SKImageInfo(sz, sz, SKColorType.Bgra8888, SKAlphaType.Unpremul);
                using var scaled = src.Resize(info, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                if (scaled == null) continue;
                var bgra = scaled.Bytes;
                var argb = new byte[bgra.Length];
                // SNI IconPixmap 规范要求 ARGB32 网络字节序（大端：[A, R, G, B]）
                for (var i = 0; i + 3 < bgra.Length; i += 4)
                {
                    argb[i + 0] = bgra[i + 3]; // A
                    argb[i + 1] = bgra[i + 2]; // R
                    argb[i + 2] = bgra[i + 1]; // G
                    argb[i + 3] = bgra[i + 0]; // B
                }
                result.Add((sz, sz, argb));
            }
        }
        catch { }
        return result;
    }

    private void WriteIconPixmapArray(ref MessageWriter writer)
    {
        var arr = writer.WriteArrayStart(DBusType.Struct);
        foreach (var (w, h, bytes) in _iconPixmaps)
        {
            writer.WriteStructureStart();
            writer.WriteInt32(w);
            writer.WriteInt32(h);
            writer.WriteArray(bytes);
        }
        writer.WriteArrayEnd(arr);
    }

    private void WriteSniPropertyValue(ref MessageWriter writer, string propName)
    {
        switch (propName)
        {
            case "Category":
                writer.WriteSignature("s");
                writer.WriteString("ApplicationStatus");
                break;
            case "Id":
                writer.WriteSignature("s");
                writer.WriteString("bilitouch");
                break;
            case "Title":
                writer.WriteSignature("s");
                writer.WriteString("BiliTouch");
                break;
            case "Status":
                writer.WriteSignature("s");
                writer.WriteString("Active");
                break;
            case "WindowId":
                writer.WriteSignature("u");
                writer.WriteUInt32(0);
                break;
            case "IconName":
            case "OverlayIconName":
            case "AttentionIconName":
            case "AttentionMovieName":
            case "IconThemePath":
                writer.WriteSignature("s");
                writer.WriteString("");
                break;
            case "IconPixmap":
                writer.WriteSignature("a(iiay)");
                WriteIconPixmapArray(ref writer);
                break;
            case "OverlayIconPixmap":
            case "AttentionIconPixmap":
                writer.WriteSignature("a(iiay)");
                var emptyArr = writer.WriteArrayStart(DBusType.Struct);
                writer.WriteArrayEnd(emptyArr);
                break;
            case "Menu":
                writer.WriteSignature("o");
                writer.WriteObjectPath(MenuObjectPath);
                break;
            case "ItemIsMenu":
                writer.WriteSignature("b");
                writer.WriteBool(false);
                break;
            case "ToolTip":
                writer.WriteSignature("(sa(iiay)ss)");
                writer.WriteStructureStart();
                writer.WriteString("");
                var ttArr = writer.WriteArrayStart(DBusType.Struct);
                writer.WriteArrayEnd(ttArr);
                writer.WriteString("BiliTouch");
                writer.WriteString("哔哩哔哩桌面客户端");
                break;
            default:
                writer.WriteSignature("s");
                writer.WriteString("");
                break;
        }
    }

    private static readonly string[] AllSniProps =
    [
        "Category", "Id", "Title", "Status", "WindowId",
        "IconName", "IconPixmap", "OverlayIconName", "OverlayIconPixmap",
        "AttentionIconName", "AttentionIconPixmap", "AttentionMovieName",
        "IconThemePath", "Menu", "ItemIsMenu", "ToolTip"
    ];

    private sealed class SniMethodHandler(LinuxTrayService owner) : IPathMethodHandler
    {
        public string Path => SniObjectPath;
        public bool HandlesChildPaths => false;

        private static ReadOnlyMemory<byte> SniIntrospectXml => """
            <interface name="org.kde.StatusNotifierItem">
              <method name="ContextMenu"><arg name="x" type="i" direction="in"/><arg name="y" type="i" direction="in"/></method>
              <method name="Activate"><arg name="x" type="i" direction="in"/><arg name="y" type="i" direction="in"/></method>
              <method name="SecondaryActivate"><arg name="x" type="i" direction="in"/><arg name="y" type="i" direction="in"/></method>
              <method name="Scroll"><arg name="delta" type="i" direction="in"/><arg name="orientation" type="s" direction="in"/></method>
              <property name="Category" type="s" access="read"/>
              <property name="Id" type="s" access="read"/>
              <property name="Title" type="s" access="read"/>
              <property name="Status" type="s" access="read"/>
              <property name="WindowId" type="u" access="read"/>
              <property name="IconName" type="s" access="read"/>
              <property name="IconPixmap" type="a(iiay)" access="read"/>
              <property name="Menu" type="o" access="read"/>
              <property name="ItemIsMenu" type="b" access="read"/>
              <property name="ToolTip" type="(sa(iiay)ss)" access="read"/>
            </interface>
            """u8.ToArray();

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            if (context.IsDBusIntrospectRequest)
            {
                context.ReplyIntrospectXml([SniIntrospectXml]);
                return ValueTask.CompletedTask;
            }

            var iface = context.Request.InterfaceAsString;
            var member = context.Request.MemberAsString;

            if (iface == PropsInterface)
            {
                if (member == "Get")
                {
                    var reader = context.Request.GetBodyReader();
                    _ = reader.ReadString(); // iface
                    var prop = reader.ReadString();
                    var writer = context.CreateReplyWriter("v");
                    try
                    {
                        owner.WriteSniPropertyValue(ref writer, prop);
                        context.Reply(writer.CreateMessage());
                    }
                    finally { writer.Dispose(); }
                    return ValueTask.CompletedTask;
                }
                if (member == "GetAll")
                {
                    var writer = context.CreateReplyWriter("a{sv}");
                    try
                    {
                        var dict = writer.WriteDictionaryStart();
                        foreach (var p in AllSniProps)
                        {
                            writer.WriteDictionaryEntryStart();
                            writer.WriteString(p);
                            owner.WriteSniPropertyValue(ref writer, p);
                        }
                        writer.WriteDictionaryEnd(dict);
                        context.Reply(writer.CreateMessage());
                    }
                    finally { writer.Dispose(); }
                    return ValueTask.CompletedTask;
                }
            }

            if (iface == SniInterface)
            {
                switch (member)
                {
                    case "Activate":
                    case "SecondaryActivate":
                        try { owner._onRestore(); } catch { }
                        ReplyEmpty(context);
                        return ValueTask.CompletedTask;
                    case "ContextMenu":
                    case "Scroll":
                        ReplyEmpty(context);
                        return ValueTask.CompletedTask;
                }
            }

            context.ReplyUnknownMethodError();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class MenuMethodHandler(LinuxTrayService owner) : IPathMethodHandler
    {
        public string Path => MenuObjectPath;
        public bool HandlesChildPaths => false;

        private static ReadOnlyMemory<byte> MenuIntrospectXml => """
            <interface name="com.canonical.dbusmenu">
              <method name="GetLayout">
                <arg name="parentId" type="i" direction="in"/>
                <arg name="recursionDepth" type="i" direction="in"/>
                <arg name="propertyNames" type="as" direction="in"/>
                <arg name="revision" type="u" direction="out"/>
                <arg name="layout" type="(ia{sv}av)" direction="out"/>
              </method>
              <method name="GetGroupProperties">
                <arg name="ids" type="ai" direction="in"/>
                <arg name="propertyNames" type="as" direction="in"/>
                <arg name="properties" type="a(ia{sv})" direction="out"/>
              </method>
              <method name="GetProperty">
                <arg name="id" type="i" direction="in"/>
                <arg name="name" type="s" direction="in"/>
                <arg name="value" type="v" direction="out"/>
              </method>
              <method name="Event">
                <arg name="id" type="i" direction="in"/>
                <arg name="eventId" type="s" direction="in"/>
                <arg name="data" type="v" direction="in"/>
                <arg name="timestamp" type="u" direction="in"/>
              </method>
              <method name="AboutToShow">
                <arg name="id" type="i" direction="in"/>
                <arg name="needUpdate" type="b" direction="out"/>
              </method>
              <property name="Version" type="u" access="read"/>
              <property name="TextDirection" type="s" access="read"/>
              <property name="Status" type="s" access="read"/>
              <property name="IconThemePath" type="as" access="read"/>
            </interface>
            """u8.ToArray();

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            if (context.IsDBusIntrospectRequest)
            {
                context.ReplyIntrospectXml([MenuIntrospectXml]);
                return ValueTask.CompletedTask;
            }

            var iface = context.Request.InterfaceAsString;
            var member = context.Request.MemberAsString;

            if (iface == PropsInterface)
            {
                if (member == "Get")
                {
                    var reader = context.Request.GetBodyReader();
                    _ = reader.ReadString();
                    var prop = reader.ReadString();
                    var writer = context.CreateReplyWriter("v");
                    try
                    {
                        WriteMenuProp(ref writer, prop);
                        context.Reply(writer.CreateMessage());
                    }
                    finally { writer.Dispose(); }
                    return ValueTask.CompletedTask;
                }
                if (member == "GetAll")
                {
                    var writer = context.CreateReplyWriter("a{sv}");
                    try
                    {
                        var d = writer.WriteDictionaryStart();
                        foreach (var p in new[] { "Version", "TextDirection", "Status", "IconThemePath" })
                        {
                            writer.WriteDictionaryEntryStart();
                            writer.WriteString(p);
                            WriteMenuProp(ref writer, p);
                        }
                        writer.WriteDictionaryEnd(d);
                        context.Reply(writer.CreateMessage());
                    }
                    finally { writer.Dispose(); }
                    return ValueTask.CompletedTask;
                }
            }

            if (iface == MenuInterface)
            {
                switch (member)
                {
                    case "GetLayout":
                    {
                        var reader = context.Request.GetBodyReader();
                        var parentId = reader.ReadInt32();
                        var writer = context.CreateReplyWriter("u(ia{sv}av)");
                        try
                        {
                            writer.WriteUInt32(1); // revision
                            if (parentId == 0)
                                WriteRootLayout(ref writer);
                            else
                                WriteSingleItemLayout(ref writer, parentId);
                            context.Reply(writer.CreateMessage());
                        }
                        finally { writer.Dispose(); }
                        return ValueTask.CompletedTask;
                    }
                    case "GetGroupProperties":
                    {
                        var reader = context.Request.GetBodyReader();
                        var ids = reader.ReadArrayOfInt32();
                        var writer = context.CreateReplyWriter("a(ia{sv})");
                        try
                        {
                            var arr = writer.WriteArrayStart(DBusType.Struct);
                            foreach (var id in ids)
                            {
                                writer.WriteStructureStart();
                                writer.WriteInt32(id);
                                WriteItemPropsDict(ref writer, id);
                            }
                            writer.WriteArrayEnd(arr);
                            context.Reply(writer.CreateMessage());
                        }
                        finally { writer.Dispose(); }
                        return ValueTask.CompletedTask;
                    }
                    case "GetProperty":
                    {
                        var reader = context.Request.GetBodyReader();
                        var id = reader.ReadInt32();
                        var name = reader.ReadString();
                        using var writer = context.CreateReplyWriter("v");
                        if (name == "label")
                        {
                            writer.WriteSignature("s");
                            writer.WriteString(id == 1 ? "显示 BiliTouch" : id == 3 ? "退出 BiliTouch" : "");
                        }
                        else if (name == "type")
                        {
                            writer.WriteSignature("s");
                            writer.WriteString(id == 2 ? "separator" : "standard");
                        }
                        else
                        {
                            writer.WriteSignature("b");
                            writer.WriteBool(true);
                        }
                        context.Reply(writer.CreateMessage());
                        return ValueTask.CompletedTask;
                    }
                    case "Event":
                    {
                        var reader = context.Request.GetBodyReader();
                        var id = reader.ReadInt32();
                        var eventId = reader.ReadString();
                        if (string.Equals(eventId, "clicked", StringComparison.OrdinalIgnoreCase))
                        {
                            if (id == 1) try { owner._onRestore(); } catch { }
                            else if (id == 3) try { owner._onExit(); } catch { }
                        }
                        ReplyEmpty(context);
                        return ValueTask.CompletedTask;
                    }
                    case "AboutToShow":
                    {
                        using var writer = context.CreateReplyWriter("b");
                        writer.WriteBool(false);
                        context.Reply(writer.CreateMessage());
                        return ValueTask.CompletedTask;
                    }
                }
            }

            context.ReplyUnknownMethodError();
            return ValueTask.CompletedTask;
        }

        private static void WriteMenuProp(ref MessageWriter writer, string prop)
        {
            switch (prop)
            {
                case "Version":
                    writer.WriteSignature("u");
                    writer.WriteUInt32(3);
                    break;
                case "TextDirection":
                    writer.WriteSignature("s");
                    writer.WriteString("ltr");
                    break;
                case "Status":
                    writer.WriteSignature("s");
                    writer.WriteString("normal");
                    break;
                case "IconThemePath":
                    writer.WriteSignature("as");
                    writer.WriteArray(Array.Empty<string>());
                    break;
                default:
                    writer.WriteSignature("s");
                    writer.WriteString("");
                    break;
            }
        }

        private static void WriteRootLayout(ref MessageWriter writer)
        {
            writer.WriteStructureStart();
            writer.WriteInt32(0);
            var rootProps = writer.WriteDictionaryStart();
            writer.WriteDictionaryEntryStart();
            writer.WriteString("children-display");
            writer.WriteSignature("s");
            writer.WriteString("submenu");
            writer.WriteDictionaryEnd(rootProps);

            var children = writer.WriteArrayStart(DBusType.Variant);
            WriteChildVariant(ref writer, 1);
            WriteChildVariant(ref writer, 2);
            WriteChildVariant(ref writer, 3);
            writer.WriteArrayEnd(children);
        }

        private static void WriteChildVariant(ref MessageWriter writer, int id)
        {
            writer.WriteSignature("(ia{sv}av)");
            WriteSingleItemLayout(ref writer, id);
        }

        private static void WriteSingleItemLayout(ref MessageWriter writer, int id)
        {
            writer.WriteStructureStart();
            writer.WriteInt32(id);
            WriteItemPropsDict(ref writer, id);
            var emptyChildren = writer.WriteArrayStart(DBusType.Variant);
            writer.WriteArrayEnd(emptyChildren);
        }

        private static void WriteItemPropsDict(ref MessageWriter writer, int id)
        {
            var dict = writer.WriteDictionaryStart();
            if (id == 2)
            {
                writer.WriteDictionaryEntryStart();
                writer.WriteString("type");
                writer.WriteSignature("s");
                writer.WriteString("separator");
            }
            else if (id is 1 or 3)
            {
                writer.WriteDictionaryEntryStart();
                writer.WriteString("label");
                writer.WriteSignature("s");
                writer.WriteString(id == 1 ? "显示 BiliTouch" : "退出 BiliTouch");

                writer.WriteDictionaryEntryStart();
                writer.WriteString("enabled");
                writer.WriteSignature("b");
                writer.WriteBool(true);

                writer.WriteDictionaryEntryStart();
                writer.WriteString("visible");
                writer.WriteSignature("b");
                writer.WriteBool(true);
            }
            writer.WriteDictionaryEnd(dict);
        }
    }

    private static void ReplyEmpty(MethodContext context)
    {
        if (context.NoReplyExpected) return;
        using var writer = context.CreateReplyWriter(null);
        context.Reply(writer.CreateMessage());
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _isRegistered = false;
        var conn = Interlocked.Exchange(ref _connection, null);
        if (conn != null)
        {
            try { conn.RemoveMethodHandler(SniObjectPath); } catch { }
            try { conn.RemoveMethodHandler(MenuObjectPath); } catch { }
            try { conn.Dispose(); } catch { }
        }
    }
}
