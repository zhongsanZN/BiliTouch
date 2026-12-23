using System;
using System.IO;
using BiliTouch.Helpers;
using BiliTouch.Models;
using BiliTouch.Services;
using BiliTouch.WinUI.Helpers.Touch;
using BiliTouch.WinUI.Controls;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;

namespace BiliTouch.WinUI.Helpers;

/// <summary>视频卡片右键 / 触屏长按菜单的可选定制项。</summary>
public sealed class VideoCardMenuOptions
{
    public string? PlayLabel { get; init; }
    public Action<VideoItem>? OnPlay { get; init; }
    public string? SecondaryOpenLabel { get; init; }
    public Action<VideoItem>? OnSecondaryOpen { get; init; }
    public string? ExtraActionLabel { get; init; }
    public string ExtraActionGlyph { get; init; } = "\uE74D";
    public Action<VideoItem>? OnExtraAction { get; init; }
    public bool HideWatchLater { get; init; }
    public bool HideCache { get; init; }
    public bool HideBlockActions { get; init; }
    public Action<VideoItem>? OnAfterBlock { get; init; }
    public Action<string>? OnFeedback { get; init; }
}

/// <summary>
/// 全站统一的视频卡片右键 / 触屏长按菜单辅助器：
/// - 保持 ManipulationMode=System、不调用 CapturePointer，零滑动干扰；
/// - 触屏/触控笔长按触发 Holding(Started) 后自动抑制系统尾随合成的 RightTapped，彻底杜绝菜单闪退/双弹；
/// - 横滑切页期间自动忽略误触长按，并支持按需定制反馈通道（如独立播放窗内走 ShowHud）。
/// </summary>
public static partial class VideoCardContextMenuHelper
{
    /// <summary>
    /// 为任意元素挂载「触屏长按 / 鼠标右键 / 触控板双指点按」自定义菜单触发器，
    /// 返回的委托可用于在 Tapped 回调里拦截长按抬手后的偶发误点击。
    /// </summary>
    public static Func<bool> AttachGesture(
        FrameworkElement target,
        Action<FrameworkElement, Point?> showMenu,
        FrameworkElement? menuAnchor = null,
        Action? onBeforeShow = null,
        Func<DependencyObject?, bool>? shouldIgnoreSource = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(showMenu);

        target.IsHoldingEnabled = true;
        target.IsRightTapEnabled = true;

        long lastHoldTick = 0;

        target.Holding += (_, e) =>
        {
            if (e.HoldingState != HoldingState.Completed) return;
            if (WinUiHorizontalSwipe.AnyTouchHorizontalActive || WinUiHorizontalSwipe.ShouldSuppressTap)
                return;
            if (shouldIgnoreSource != null && shouldIgnoreSource(e.OriginalSource as DependencyObject))
                return;

            lastHoldTick = Environment.TickCount64;
            e.Handled = true;
            onBeforeShow?.Invoke();
            var anchor = menuAnchor ?? target;
            if (anchor.XamlRoot == null) return;
            showMenu(anchor, e.GetPosition(anchor));
        };

        target.RightTapped += (_, e) =>
        {
            if (shouldIgnoreSource != null && shouldIgnoreSource(e.OriginalSource as DependencyObject))
                return;

            // 触屏长按抬手时 Windows 会合成一条 Touch RightTapped，拦截避免二次弹出或关闭刚开的菜单
            if (e.PointerDeviceType == PointerDeviceType.Touch)
            {
                e.Handled = true;
                return;
            }
            // 触控笔 press-and-hold 已由 Holding 处理，800ms 内抑制尾随合成 RightTapped（保留笔侧键右键）
            if (Environment.TickCount64 - lastHoldTick < 800)
            {
                e.Handled = true;
                return;
            }

            e.Handled = true;
            onBeforeShow?.Invoke();
            var anchor = menuAnchor ?? target;
            if (anchor.XamlRoot == null) return;
            showMenu(anchor, e.GetPosition(anchor));
        };

        return () => Environment.TickCount64 - lastHoldTick < 600;
    }

    /// <summary>
    /// 为任意视频卡片挂载全站统一右键 / 触屏长按菜单，返回长按后短暂抑制 Tapped 的检查委托。
    /// </summary>
    public static Func<bool> Attach(
        FrameworkElement target,
        Func<VideoItem?> itemProvider,
        Func<VideoCardMenuOptions?>? optionsProvider = null,
        FrameworkElement? menuAnchor = null,
        Action? onBeforeShow = null,
        Func<DependencyObject?, bool>? shouldIgnoreSource = null)
    {
        ArgumentNullException.ThrowIfNull(itemProvider);
        IslandMotion.Attach(target, () => IslandTask.From(itemProvider()));
        var press=new VideoCardPress(target,menuAnchor??target,()=>IslandTask.From(itemProvider()),
            (anchor,pos)=>
            {
                var item=itemProvider();
                if (item==null) return;
                onBeforeShow?.Invoke();
                ShowAt(anchor,item,pos,optionsProvider?.Invoke());
            },shouldIgnoreSource);
        return ()=>press.Suppress;
    }

    public static Func<bool> Attach(
        FrameworkElement target,
        Func<VideoItem?> itemProvider,
        VideoCardMenuOptions? options,
        FrameworkElement? menuAnchor = null,
        Action? onBeforeShow = null,
        Func<DependencyObject?, bool>? shouldIgnoreSource = null) =>
        Attach(target, itemProvider, options == null ? null : () => options, menuAnchor, onBeforeShow, shouldIgnoreSource);

    public static void ShowAt(
        FrameworkElement anchor,
        VideoItem item,
        Point? position = null,
        VideoCardMenuOptions? options = null)
    {
        if (anchor == null || item == null || anchor.XamlRoot == null) return;
        var flyout = BuildFlyout(item, options, anchor);
        if (!item.IsLive && IslandTask.From(item) is { } task && WinUiSeamlessTransition.MainWindow is MainWindow owner)
        {
            ShowVideoActions(anchor, position, flyout, owner, task);
            return;
        }
        if (flyout.Items.Count == 0) return;

        if (position.HasValue && double.IsFinite(position.Value.X) && double.IsFinite(position.Value.Y))
        {
            flyout.ShowAt(anchor, new FlyoutShowOptions { Position = position.Value });
        }
        else
        {
            flyout.ShowAt(anchor);
        }
    }

    public static MenuFlyout BuildFlyout(VideoItem item, VideoCardMenuOptions? options = null, FrameworkElement? anchor = null)
    {
        var flyout = new MenuFlyout();
        Action<string> notify = options?.OnFeedback ?? AppShell.ShowToast;

        if (options?.OnPlay != null)
        {
            var miPlay = new MenuFlyoutItem
            {
                Text = string.IsNullOrWhiteSpace(options.PlayLabel) ? "播放视频" : options.PlayLabel,
                Icon = new FontIcon { Glyph = "\uE768" }
            };
            miPlay.Command = new MenuAction(() => options.OnPlay(item));
            flyout.Items.Add(miPlay);
        }

        if (options?.OnSecondaryOpen != null && !string.IsNullOrWhiteSpace(options.SecondaryOpenLabel))
        {
            var miSecondary = new MenuFlyoutItem
            {
                Text = options.SecondaryOpenLabel,
                Icon = new FontIcon { Glyph = "\uE8A7" }
            };
            miSecondary.Command = new MenuAction(() => options.OnSecondaryOpen(item));
            flyout.Items.Add(miSecondary);
        }

        if (!string.IsNullOrWhiteSpace(item.Cover))
        {
            AddSeparatorIfNeeded(flyout);
            var miPreview = new MenuFlyoutItem { Text = "预览封面", Icon = new FontIcon { Glyph = "\uE8B9" } };
            miPreview.Command = new MenuAction(() => AppShell.OpenImagePreview(item.Cover));
            flyout.Items.Add(miPreview);

            var miDownloadCover = new MenuFlyoutItem { Text = "下载封面到本地", Icon = new FontIcon { Glyph = "\uE896" } };
            miDownloadCover.Command = new MenuAction(async () =>
            {
                try
                {
                    var cached = File.Exists(item.Cover)
                        ? item.Cover
                        : await WinUiImageCache.EnsureCachedAsync(WinUiImageCache.NormalizeBiliImageUrl(item.Cover, 0));
                    if (cached == null) { notify("封面下载失败"); return; }
                    var destDir = AppPaths.DownloadDir;
                    Directory.CreateDirectory(destDir);
                    var ext = Path.GetExtension(cached);
                    if (string.IsNullOrWhiteSpace(ext)) ext = ".jpg";
                    var tag = !string.IsNullOrWhiteSpace(item.Bvid)
                        ? item.Bvid
                        : (item.RoomId > 0 ? $"live{item.RoomId}" : "media");
                    var file = Path.Combine(destDir, $"cover_{tag}_{DateTime.Now:yyyyMMddHHmmss}{ext}");
                    File.Copy(cached, file, overwrite: true);
                    notify($"封面已保存至 {Path.GetFileName(file)}");
                }
                catch (Exception ex)
                {
                    CoreHost.ReportError(ex);
                    notify($"封面保存失败：{ex.Message}");
                }
            });
            flyout.Items.Add(miDownloadCover);
        }

        var isVod = !item.IsLive && !string.IsNullOrWhiteSpace(item.Bvid);
        var hideLater = options?.HideWatchLater == true
            || string.Equals(options?.ExtraActionLabel, "移出稍后再看", StringComparison.Ordinal);

        if (isVod && (options?.HideCache != true || !hideLater))
        {
            if (options?.HideCache != true)
            {
                AddSeparatorIfNeeded(flyout);
                var miCache = new MenuFlyoutItem { Text = "缓存视频", Icon = new FontIcon { Glyph = "\uE896" } };
                miCache.Command = new MenuAction(async () =>
                {
                    try
                    {
                        var (ok, err, detail) = await CoreSvc.Api.GetVideoAsync(item.Bvid);
                        if (!ok || detail == null || detail.Cid <= 0)
                        {
                            notify($"缓存失败：{err ?? "无法解析分 P"}");
                            return;
                        }
                        CoreOfflineDownloadService.Instance.Enqueue(
                            item.Bvid, detail.Cid, detail.Title, detail.Owner, detail.Pic, CoreSvc.Settings.PreferredQualityQn);
                        notify($"已加入离线缓存：{detail.Title}");
                    }
                    catch (Exception ex) { CoreHost.ReportError(ex); notify($"缓存失败：{ex.Message}"); }
                });
                flyout.Items.Add(miCache);
            }

            if (!hideLater)
            {
                AddSeparatorIfNeeded(flyout);
                var miLater = new MenuFlyoutItem { Text = "加入稍后再看", Icon = new FontIcon { Glyph = "\uE7C1" } };
                miLater.Command = new MenuAction(async () =>
                {
                    try
                    {
                        if (!CoreSvc.Session.HasLogin) { notify("请先登录账号"); return; }
                        var aid = item.Aid;
                        if (aid <= 0 && !string.IsNullOrWhiteSpace(item.Bvid))
                        {
                            var det = await CoreSvc.Api.GetVideoAsync(item.Bvid);
                            if (det.ok && det.data != null) aid = det.data.Aid;
                        }
                        if (aid <= 0) { notify("无法获取稿件 avid"); return; }
                        var res = await CoreSvc.Api.AddWatchLaterAsync(aid);
                        if (res.ok) UserStateBus.Instance.PublishWatchLater(aid, item.Bvid, added: true);
                        if (!res.ok || (anchor?.DataContext is VideoItem current && current.Bvid != item.Bvid) ||
                            !ActionReaction.Show(anchor, BrandCue.Record))
                            notify(res.ok ? "已加入稍后再看" : $"操作失败：{res.err}");
                    }
                    catch (Exception ex) { CoreHost.ReportError(ex); notify($"操作失败：{ex.Message}"); }
                });
                flyout.Items.Add(miLater);
            }
        }

        if (item.OwnerMid > 0)
        {
            AddSeparatorIfNeeded(flyout);
            var upLabel = string.IsNullOrWhiteSpace(item.Author)
                ? "进入 UP 主主页"
                : $"进入 {TruncateLabel(item.Author, 12)} 的主页";
            var miSpace = new MenuFlyoutItem { Text = upLabel, Icon = new FontIcon { Glyph = "\uE77B" } };
            miSpace.Command = new MenuAction(() => AppShell.OpenUserSpace(item.OwnerMid, item.Author));
            flyout.Items.Add(miSpace);
        }

        var canBlockUp = options?.HideBlockActions != true
            && (!string.IsNullOrWhiteSpace(item.Author) || item.OwnerMid > 0);
        var canBlockTitle = options?.HideBlockActions != true
            && !string.IsNullOrWhiteSpace(item.Title);
        var targetUrl = ResolveMediaUrl(item);

        if (canBlockUp || canBlockTitle || !string.IsNullOrEmpty(targetUrl))
        {
            AddSeparatorIfNeeded(flyout);

            if (canBlockUp)
            {
                var miBlockUp = new MenuFlyoutItem { Text = "屏蔽此 UP 主", Icon = new FontIcon { Glyph = "\uE8F8" } };
                miBlockUp.Command = new MenuAction(() =>
                {
                    CoreFilterService.Instance.BlockUp(item.Author, item.OwnerMid);
                    options?.OnAfterBlock?.Invoke(item);
                    notify($"已屏蔽 UP 主：{item.Author}");
                });
                flyout.Items.Add(miBlockUp);
            }

            if (canBlockTitle)
            {
                var miBlockTitle = new MenuFlyoutItem { Text = "屏蔽此标题", Icon = new FontIcon { Glyph = "\uE7BA" } };
                miBlockTitle.Command = new MenuAction(() =>
                {
                    CoreFilterService.Instance.BlockTitle(item.Title);
                    options?.OnAfterBlock?.Invoke(item);
                    notify("已屏蔽此视频标题");
                });
                flyout.Items.Add(miBlockTitle);
            }

            if (!string.IsNullOrEmpty(targetUrl))
            {
                var miOpenBrowser = new MenuFlyoutItem { Text = "在浏览器中打开", Icon = new FontIcon { Glyph = "\uE8A7" } };
                miOpenBrowser.Command = new MenuAction(() =>
                {
                    if (!LinkLauncher.OpenInSystemBrowser(targetUrl))
                        notify("无法打开浏览器：链接无效或协议不受支持");
                });
                flyout.Items.Add(miOpenBrowser);

                var miCopy = new MenuFlyoutItem { Text = "复制链接", Icon = new FontIcon { Glyph = "\uE8C8" } };
                miCopy.Command = new MenuAction(() =>
                {
                    var dp = new DataPackage();
                    dp.SetText(targetUrl);
                    Clipboard.SetContent(dp);
                    try { Clipboard.Flush(); } catch { }
                    notify("已复制链接到剪贴板");
                });
                flyout.Items.Add(miCopy);
            }
        }

        if (!string.IsNullOrWhiteSpace(options?.ExtraActionLabel) && options.OnExtraAction != null)
        {
            AddSeparatorIfNeeded(flyout);
            var miExtra = new MenuFlyoutItem
            {
                Text = options.ExtraActionLabel,
                Icon = new FontIcon { Glyph = options.ExtraActionGlyph }
            };
            miExtra.Command = new MenuAction(() => options.OnExtraAction(item));
            flyout.Items.Add(miExtra);
        }

        return flyout;
    }

    private static string ResolveMediaUrl(VideoItem item)
    {
        if (item.IsLive && item.RoomId > 0)
            return $"https://live.bilibili.com/{item.RoomId}";
        if (!string.IsNullOrWhiteSpace(item.Bvid))
            return $"https://www.bilibili.com/video/{item.Bvid}";
        return "";
    }

    private static string TruncateLabel(string text, int maxChars)
    {
        var t = text.Trim();
        return t.Length <= maxChars ? t : t[..maxChars] + "…";
    }

    private static void AddSeparatorIfNeeded(MenuFlyout flyout)
    {
        if (flyout.Items.Count > 0 && flyout.Items[^1] is not MenuFlyoutSeparator)
            flyout.Items.Add(new MenuFlyoutSeparator());
    }
}
