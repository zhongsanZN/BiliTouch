using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using BiliTouch.Helpers;
using BiliTouch.Services;
using BiliTouch.ViewModels;
using BiliTouch.Views;

namespace BiliTouch;

public partial class App : Application
{
    /// <summary>
    /// 程序版本号 —— **单一来源**, 改版本只动这一处。
    /// 同步点(漏一个就会出现"关于页写 1.2.3、安装包文件名还是 1.2.2"这种不一致):
    ///   BiliTouch.csproj 的 &lt;Version&gt;、Publish\installer.iss 的 MyAppVersion、发布.ps1 的默认 $Version。
    /// </summary>
    private const string DefaultVersion = "0.3.16";
    public static readonly string AppVersion = ResolveAppVersion();

    private static string ResolveAppVersion()
    {
        var info = typeof(App).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(info)) return DefaultVersion;
        var plus = info.IndexOf('+');
        return (plus >= 0 ? info[..plus] : info).Trim();
    }

    public static MainViewModel MainVm { get; } = new();

    /// <summary>
    /// "程序真的要退出了"。
    ///
    /// 为什么需要它: 关闭键默认是"最小化到托盘"(见 MainWindow.OnClosing), 那条路径会
    /// Cancel 掉关闭事件 —— 而托盘菜单的「退出」和系统关机走的是同一个应用退出流程,
    /// 必须能绕过它。所有"确实要退出"的入口先把这个置 true 再 Shutdown。
    /// </summary>
    public static bool IsExiting { get; set; }

    /// <summary>
    /// 本次进程是否强制静音(由 --mute 启动参数置位)。
    /// ★ 不落盘: 只在这一次运行生效, 用户下次正常启动仍用自己设的音量。
    /// </summary>
    public static bool MuteForThisRun { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        CoreHost.AppVersion = AppVersion;
        CoreHost.ErrorReporter = ReportError;
        CoreHost.UiDispatcher = new WpfUiDispatcher(Dispatcher);

        // Isolated publishing verification runs before the single-instance/user-profile path.
        if (e.Args.Contains("--verify-publish"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = PublishVerification.RunAsync(this, e.Args);
            return;
        }

        // 退出全屏不闪退的专项自证(2026-11-08): 反复进出全屏并确认画面还在推进。
        // ★ 与 --verify-publish 同样放在最前面: 它要隔离配置目录、且不该被单实例闸门挡掉
        //   (装好的程序可能已经在跑, 探针是**另一次**启动, 拿不到单实例就会静默退出)。
        if (e.Args.Contains("--verify-fullscreen"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = FullscreenVerification.RunAsync(this, e.Args);
            return;
        }


        // ★ `--mute`: 启动即静音(2026-11-04, 用户要求"测试的时候不要有声音")。
        //   放在最前面: 任何窗口/播放器创建之前就把音量落成 0, 免得起播瞬间漏一声。
        //   ★ 只在本次进程生效, **不写回 settings.json** —— 用户下次正常启动时
        //     仍是他自己设的音量, 不会因为"测过一次"就被永久静音。
        if (e.Args.Any(a => string.Equals(a, "--mute", StringComparison.OrdinalIgnoreCase)))
        {
            MuteForThisRun = true;
        }

        // ★★★ 单实例闸门必须放在**最前面**, 在初始化任何服务之前。
        //   为什么: 第二个实例一旦跑起来, 它会 Load 同一份 session.json/settings.json,
        //   再 Save 回去就会覆盖第一个进程刚写的状态(登录态/设置互相打架), 还会多占一份
        //   LibVLC 原生库。所以"不是第一个"时要把整个启动流程掐掉。
        //   把已在跑的实例叫到前台这件事由 SingleInstance 自己通过管道转达(见该文件)。
        if (!SingleInstance.Acquire())
        {
            // 不建任何窗口, 直接退出。用 Shutdown() 而不是 Environment.Exit():
            // 这时还没有窗口/托盘资源, 但走 WPF 的正规退出路径更稳。
            Shutdown();
            return;
        }

        // 系统关机/注销: 必须真的退出, 不能因为"关闭到托盘"把注销流程卡住
        SessionEnding += (_, _) => IsExiting = true;

        // 初始化数据目录与各项服务
        AppPaths.Init();
        Svc.Settings.Load();
        // 先读取用户偏好，再在创建任何窗口前应用渲染模式。
        RenderPolicy.ApplyProcessRenderMode();
        FilterService.Instance.Reload();
        Svc.Theme.Initialize();
        Svc.Session.Load();
        // 本机观看历史(history.json)已整体移除: 历史统一看 B 站账号的云端记录。
        // 旧文件不读取也不删除 —— 万一用户日后需要, 数据还在原处。
        Svc.SearchHistory.Load();

        // 本机收藏夹(favorites.json)已整体移除: 收藏统一走 B 站账号的云端收藏夹。
        // 旧文件不再读取, 也不主动删除 —— 万一用户日后需要, 数据还在原处。

        // 后台预热 LibVLC 原生库。
        // 原生库初始化 + 插件扫描有几百毫秒开销, 提前到启动阶段跑, 首次点开视频更快;
        // 同时它也是进程级单例(见 VlcCore), 避免播放器窗口反复开关导致的原生崩溃。
        VlcCore.Prewarm();

        // 全局中键自动滚动(浏览器同款): 注册 ScrollViewer 类处理器, 一次装好全应用生效
        MiddleClickAutoscroll.Install();
        TouchSupport.Install();

        // 顺带清理短视频的本地合流缓存(vcache)。
        // 平时每次合流完都会清一次, 这里再补一道: 用户如果从此不再看短视频,
        // 那批文件就再也没机会被清理了。放线程池里跑, 不占启动时间。
        _ = System.Threading.Tasks.Task.Run(ShortVideoCache.Prune);

        // 全局异常兜底: 记录到文件并提示, 避免直接闪退
        DispatcherUnhandledException += (_, args) =>
        {
            ReportError(args.Exception);
            MessageBox.Show(
                "程序遇到一个错误, 已记录到\n" + AppPaths.LogFile + "\n\n" + args.Exception.Message,
                "BiliTouch 出错了", MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) ReportError(ex);
        };

        // 首次启动: 先过免责声明这道门。
        // 放在建主窗口**之前** —— 不同意就直接 Shutdown, 用户不该看到主界面一闪而过。
        // 老版本升级上来的用户也会被问一次: 声明里有"账号风控/数据丢失风险自担"这类实质内容,
        // 让所有人在同一份文本上确认一次更稳妥。
        if (!Svc.Settings.DisclaimerAccepted)
        {
            // ★ 这一句是"点了同意却退出了程序"的修复。
            //
            // App.xaml 里 ShutdownMode = OnMainWindowClose, 而 WPF 会把**第一个创建的窗口**
            // 认成 Application.MainWindow —— 在这里就是免责声明窗口。于是用户点「同意并继续」、
            // 窗口一关, WPF 认为"主窗口关闭了", 直接在 OnStartup 里把整个进程 Shutdown 掉,
            // 后面那两行创建主窗口的代码根本来不及执行。对外表现就是: 同意完程序自己没了。
            //
            // 改法: 过声明这道门期间先切到"只有显式 Shutdown 才退出", 拿到真正的主窗口后再改回去。
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            var disclaimer = new Views.Windows.DisclaimerWindow();
            disclaimer.ShowDialog();
            if (!disclaimer.Agreed)
            {
                Shutdown();
                return;
            }
            Svc.Settings.AcceptDisclaimer();
        }

        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var main = new MainWindow();
        SvcWindow.Main = main;
        Svc.Navigate = new NavigationDispatcher(main);
        // 显式指定主窗口, 并把关窗即退出这条规则挂到它身上
        // (声明窗口已经占过一次 MainWindow 的位置, 这里不重新指认的话关掉主窗口不会退出程序)
        MainWindow = main;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        Svc.MessageUnread.Start();
        main.Activated += (_, _) => _ = Svc.MessageUnread.RefreshAsync();
        main.Show();

        // ★ 预热播放器窗口(2026-11-04): 主窗口起来后**空闲**时把 PlayerWindow 建出来。
        //
        // ★★★ 2026-11-04 二次修: 预热**不再 Show 窗口**。
        //   原因(桌面上一块黑的根因): LibVLC 的 VideoView 是 HwndHost, 里面是**原生子窗口**,
        //   WPF 的 Opacity 管不到它 —— 一 Show 那块黑色视频区就直接画到桌面上。
        //   现在 WarmUp 只做"构造 + 一次 Measure/Arrange"(不 Show), 见 WarmUp 的说明。
        //   代价是 HwndHost 的原生窗口仍要在首次播放时创建(几十毫秒), 换来绝不出脏东西。
        //
        // ★ 因此这里也不再需要"抢回前台"的补偿动作 —— 窗口根本没显示过, 不会抢焦点。
        //   ★ 用 Background 优先级: 首页的首次布局/封面解码优先, 别和启动抢 UI 线程。
        //   ★ 失败静默(见 WarmUp 的 catch): 预热是优化, 不是功能。
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
            new Action(() =>
            {
                try { Svc.Player.WarmUp(); }
                catch { /* 预热是优化, 任何异常都不影响启动 */ }
            }));

        // 系统托盘: 双击回主界面, 右键可退出(失败只记日志, 不影响启动)
        TrayService.Instance.Initialize();

        // ★ 补齐写操作风控 Cookie(2026-11-12 修"换了扫码登录之后点赞报风控"):
        //   用户的 session.json 是上一版登录流程写的, 里面没有 b_nut/sid 这几项,
        //   而它们在 WebView2 的 Profile 里本来就躺着。启动后读一次即可, 用户无感 ——
        //   否则就得让用户"退出登录再登一次"才能用上点赞, 对这个修复来说太贵。
        //   后台做、不 await: WebView2 初始化要几百毫秒, 不能挡启动。
        // ★ 写操作风控预热(2026-10-12 用户报"冷门视频点赞报 -352 风控依然存在"):
        //   把设备指纹激活(buvid ExClimbWuzhi)提前到启动时做, 而不是等用户第一次点赞。
        //   否则用户点下点赞的那一刻要多等一次网络往返, 体感就是"点了没反应"。
        //   只读的静默请求, 失败无副作用。
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            await System.Threading.Tasks.Task.Delay(1500);
            try { await Svc.Api.WarmUpWriteAsync(); } catch { /* 预热失败不阻塞启动 */ }
        });

        BackfillRiskCookiesAsync();

        // ★ 用户**又双击了一次 exe**: 已经在跑的这个实例收到管道通知, 把主窗口叫到前台。
        //   只挡"不双开"而不做这件事, 用户看到的是"双击图标毫无反应", 会以为程序坏了。
        //   ShowRequested 在后台线程触发, 这里派发回 UI 线程再碰窗口。
        SingleInstance.ShowRequested += () =>
            Dispatcher.BeginInvoke(new Action(() =>
            {
                // 复用托盘那套"显示主窗口"的逻辑(它已经处理了最小化还原 + Show + Activate)
                TrayService.Instance.ShowMainWindow();
                // 顺带把主窗口置顶闪一下: 只 Activate 有时会被其它前台窗口压住
                if (SvcWindow.Main is { } w)
                {
                    if (w.WindowState == WindowState.Minimized)
                        w.WindowState = WindowState.Normal;
                    w.Show();
                    w.Activate();
                    w.Topmost = true;
                    w.Topmost = false;   // 立刻取消: 只是借它把窗口顶到最前, 不做常驻置顶
                    w.Focus();
                }
            }));

        // 自动检查更新: 主界面起来后等 6 秒再查(避开启动高峰, 也别让"检查"和首屏加载抢网络)。
        // 查询本身是匿名请求、失败静默, 细节见 UpdateChecker.AutoCheckAsync。
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            await System.Threading.Tasks.Task.Delay(6000);
            await UpdateChecker.AutoCheckAsync();
        });
    }

    /// <summary>
    /// 从 WebView2 的 Profile 补齐写操作风控 Cookie(见 <see cref="SessionManager.BackfillRiskCookies"/> 的说明)。
    ///
    /// ★ 用**隐藏**的 WebView2, 不碰用户正在看的那个 —— 初始化一个 WebView2 要几百毫秒,
    ///   不能在启动路径上同步等它, 更不能抢正在显示的控件。
    /// ★ 全程静默: 这只是"锦上添花"的补齐, 失败/取不到都只是维持原状(旧行为), 不该打扰用户。
    /// </summary>
    private static async void BackfillRiskCookiesAsync()
    {
        try
        {
            if (!Svc.Session.HasLogin) return;

            // ★★ 设备指纹(buvid3/buvid4)优先补齐, 且**不依赖 WebView2**(2026-10-12 16:33 实测):
            //   用户重新扫码登录后 session.json 里 buvid3/buvid4/b_nut 全是空的, 点赞照旧报风控。
            //   这三个值 SPI 接口就能领到, 没必要等 WebView2 起不来就整体放弃。
            //   (登录窗口里也补了一次, 但那里是 fire-and-forget 被 Close() 掐断过 —— 双保险。)
            if (string.IsNullOrEmpty(Svc.Session.Current.Buvid3) ||
                string.IsNullOrEmpty(Svc.Session.Current.Buvid4))
            {
                await Svc.Api.EnsureBuvidAsync();
            }

            if (Svc.Session.HasRiskCookies) return;

            // ★ 用主窗口里那个**隐藏**的 WebView2, 不碰用户正在看的那个 ——
            //   初始化一个 WebView2 要几百毫秒, 不能在启动路径上同步等它。
            //   它是 MainWindow 建的, 所以要等主窗口起来(Loaded 之后)才有。
            var hidden = await WaitHiddenWebViewAsync();
            if (hidden == null)
            {
                // ★ WebView2 拿不到也要把 b_nut 补上: 它是登录时刻时间戳, 不依赖浏览器
                //   (2026-10-12: 原来这里是 return, 于是"WebView2 起不来"就等于"永远不补 b_nut")
                Svc.Session.BackfillRiskCookies(new Dictionary<string, string>());
                return;
            }

            await Svc.WebView2.InitAsync(hidden);
            var cookies = await WebView2Service.ReadBiliCookiesAsync(hidden);
            Svc.Session.BackfillRiskCookies(cookies);
        }
        catch
        {
            // 静默: 补不齐就退回改动前的行为(带 6 个 Cookie), 不会更坏
        }
    }

    /// <summary>等主窗口把隐藏 WebView2 建好(最多等几秒; 拿不到就放弃补齐)</summary>
    private static async Task<Microsoft.Web.WebView2.Wpf.WebView2?>
        WaitHiddenWebViewAsync()
    {
        for (var i = 0; i < 40; i++)
        {
            if (SvcWindow.HiddenWebView is { } wv) return wv;
            await System.Threading.Tasks.Task.Delay(250);
        }
        return null;
    }

    /// <summary>记录异常到日志文件</summary>
    public static void ReportError(Exception ex)
    {
        try
        {
            // 上限保护: errors.txt 只保留最近的错误(发布后没有任何清理它的途径,
            // 无限追加会在装了几年后变成几十 MB 的"古董日志", 反而没人看)。
            // 超过 1MB 就整份重来 —— 有新错误时它马上又会有内容。
            var f = new FileInfo(AppPaths.LogFile);
            if (f.Exists && f.Length > 1024 * 1024) f.Delete();
            File.AppendAllText(AppPaths.LogFile,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>进程退出: 释放共享的 LibVLC 原生实例(窗口关闭时不释放, 避免反复创建销毁)</summary>
    protected override void OnExit(ExitEventArgs e)
    {
        Svc.MessageUnread.Stop();
        IsExiting = true;
        // 设置是"异步合并写"的(见 SettingsStore.Save), 退出前把还在队列里的最后一次写入落盘,
        // 否则刚改完设置就退出会丢(表现是"改了的选项下次启动又变回去了")
        OfflineDownloadService.Instance.Shutdown();
        Svc.Settings.Flush();
        // 托盘图标先摘: 不摘的话 Explorer 会缓存一个"幽灵图标"直到鼠标划过
        TrayService.Instance.Dispose();
        VlcCore.Shutdown();
        base.OnExit(e);
    }
}
