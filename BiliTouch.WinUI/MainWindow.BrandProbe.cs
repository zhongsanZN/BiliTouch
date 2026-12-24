using BiliTouch.Services;
using BiliTouch.Models;
using BiliTouch.WinUI.Controls;
using BiliTouch.WinUI.Helpers;
using BiliTouch.WinUI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.IO;

namespace BiliTouch.WinUI;

public sealed partial class MainWindow
{
    private async Task ProbeBrandAsync(string folder)
    {
        void Check(bool ok, string note)
        {
            if (!ok) throw new InvalidOperationException(note);
            File.AppendAllText(Path.Combine(folder, "brand.txt"), "PASS " + note + Environment.NewLine);
        }
        async Task Capture(string name, UIElement target) =>
            await WinUiVisualAudit.CaptureElementPngAsync(target, Path.Combine(folder, name + ".png"));

        WindowChromeHelper.ResizeClientDip(this, 1120, 760);
        await Task.Delay(550);
        Check(BrandMark.CanAnimate && HomeBrand.IsLoaded, "system animations and visible logo");
        if (Environment.GetEnvironmentVariable("BILITOUCH_BRAND_DOMAINS_ONLY") == "1")
        {
            await ProbeBrandDomainsAsync(folder, Check);
            return;
        }
        if (Environment.GetEnvironmentVariable("BILITOUCH_ACTIONS_ONLY") != "1")
        {
            await Capture("Portrait", HomeBrand);
            foreach (var clip in Enum.GetValues<BrandClip>())
            {
                HomeBrand.Play(clip);
                for (int i = 0; i < 60 && !HomeBrand.Running && HomeBrand.Busy; ++i) await Task.Delay(20);
                Check(HomeBrand.Running, "opened " + clip);
                var (frames, repeats, _) = BrandMark.Describe(clip);
                await Task.Delay(clip == BrandClip.Peek ? 200 : frames * 15);
                await Capture(clip.ToString(), HomeBrand);
                if (clip == BrandClip.Peek)
                {
                    await Task.Delay(450);
                    await Capture("peek-late", HomeBrand);
                }
                for (int i = 0; i < 150 && HomeBrand.Busy; ++i) await Task.Delay(20);
                Check(!HomeBrand.Busy, $"restored {clip} after {frames * repeats} frames");
            }
            await Capture("Restored", HomeBrand);
            // 使用生产时钟和可见性回调，显式模拟焦点，避免依赖系统前台窗口。
            _brandEnabled = true;
            CoreSvc.Settings.BrandMotionMode = BrandMode.Lively;
            SetBrandActive(true);
            Check(BrandVisible && _brandClock.IsEnabled, "home starts clock");
            for (int i = 0; i < 100 && !HomeBrand.Running; i++) await Task.Delay(20);
            Check(HomeBrand.Running && HomeBrand.Current == BrandClip.Peek && HomeBrand.Resting, "entry is only peek over resident portrait");
            await Task.Delay(700);
            await Capture("Entrance", HomeBrand);
            await Task.Delay(900);
            Check(!HomeBrand.Busy && HomeBrand.Resting && HomeBrand.PeriodClip == GreetingPeriod.At(DateTime.Now).Clip, "entry hands off to current period loop");
            await Capture("Rest", HomeBrand);
            if (Environment.GetEnvironmentVariable("BILITOUCH_IDLE_CAPTURE") == "1")
                for (int i = 0; i < 55; ++i)
                {
                    await Task.Delay(53);
                    await Capture("Blink-" + i, HomeBrand);
                }
            SetBrandActive(false);
            Check(!HomeBrand.Busy && HomeBrand.Resting && _brandClock.IsEnabled, "visible background keeps period loop");
            SetBrandActive(true);
            await Task.Delay(1000);
            Check(!HomeBrand.Busy && HomeBrand.Resting, "refocus resumes only idle");
            CoreSvc.Settings.SkinEffects = true;
            CoreSvc.Settings.SkinId = "";
            OnCacheCompleted();
            await Task.Delay(420);
            Check(HomeBrand.Running, "fresh cache completes on visible rail");
            await Capture("CacheCompleted", HomeBrand);
            await Task.Delay(850);
            OnCacheCompleted();
            Check(!HomeBrand.Busy, "batch downloads do not repeat");
            _signals = new BrandSignals();
            Check(!BrandLogo.IsTapEnabled && !BrandLogo.IsDoubleTapEnabled && !BrandLogo.IsHoldingEnabled &&
                ToolTipService.GetToolTip(BrandLogo) == null, "mascot has no tap, hold or partition hint");
            OpenPartitionPanel(BrandLogo);
            Check(PartitionPanel.Visibility == Visibility.Collapsed, "mascot cannot anchor partitions");
            OpenPartitionPanel(_homePage.PartitionButtonElement);
            Check(PartitionPanel.Visibility == Visibility.Visible, "home partition button works");
            Check(!_brandClock.IsEnabled, "partition suspends clock");
            HidePartitionPanel();
            await AuditIslandDropAsync(folder, SearchTask("记录"), 0);
            await Task.Delay(380);
            Check(HomeBrand.Running, "successful island drop plays record");
            await Capture("Recorded", HomeBrand);
            await Task.Delay(850);
            Check(!HomeBrand.Busy && HomeBrand.Resting, "record returns to idle");
            await Capture("AfterRecord", HomeBrand);
            BeginDrag(SearchTask("取消"), null, EndDrag);
            EndDrag();
            Check(!HomeBrand.Busy, "cancelled drag stays still");
            HomeBrand.Play(BrandClip.Pat);
            SelectNav(3);
            await Task.Delay(600);
            Check(!HomeBrand.Busy && _brandClock.IsEnabled && HomeBrand.Resting, "navigation keeps the visible mascot alive");
            var settings = _settingsPage!;
            var box = (ComboBox)settings.FindName("BrandModeBox");
            foreach (var mode in Enum.GetValues<BrandMode>())
            {
                box.SelectedIndex = (int)mode;
                Check(CoreSvc.Settings.BrandMotionMode == mode, "selection " + mode);
                if (mode == BrandMode.Static)
                    Check(HomeBrand.Background is Microsoft.UI.Xaml.Media.ImageBrush && !HomeBrand.Resting &&
                        !HomeBrand.Busy && HomeBrand.PeriodClip == null, "static shows original logo");
            }
            box.SelectedIndex = (int)BrandMode.Lively;
            var options = (FrameworkElement)settings.FindName("BrandOptions");
            options.StartBringIntoView();
            await Task.Delay(500);
            await Capture("Settings", options);
            await Capture("General", UiScaleHost);
            CoreSvc.Settings.SaveNow();
            var loaded = new SettingsStore();
            loaded.Load();
            Check(loaded.BrandMotionMode == BrandMode.Lively, "mode restored");
        }
        CoreSvc.Settings.BrandMotionMode = BrandMode.Lively;
        var card = new DynamicCardControl
        {
            Width = 480, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Item = new DynamicItem { Kind = DynamicKind.Video, AuthorName = "中三", PubAction = "投稿了视频",
                Video = new VideoItem { Title = "长按三连", Bvid = "BV-local-probe" } }
        };
        Grid.SetColumnSpan(card, 2);
        Canvas.SetZIndex(card, 120);
        RootGrid.Children.Add(card);
        await Task.Delay(300);
        CoreSvc.Settings.SkinEffects = true;
        CoreSvc.Settings.SkinId = "";
        var ring = card.PreviewTripleForAudit();
        ring.Update(.72);
        await Task.Delay(400);
        await Capture("Hold", ring);
        Check(ring.IsLoaded, "floating triple ring loaded");
        ring.Update(1);
        ring.Complete(true);
        await Task.Delay(1580);
        Check(ring.Reaction.ShowingTen, "default dynamic shows ten at button");
        await Capture("TenRing", ring);
        foreach (var skin in new[]{ WinUiThemeManager.SkinStarParty, WinUiThemeManager.SkinHonkaiStarRail, WinUiThemeManager.SkinPhantomBlade })
        {
            CoreSvc.Settings.SkinId = skin;
            WinUiThemeManager.NotifySkinChanged();
            card.Item = new DynamicItem { Kind = DynamicKind.Video, AuthorName = "中三", Video = card.Item.Video };
            await Task.Delay(120);
            Check(!WinUiThemeReactionHost.DefaultEnabled, "no default feedback " + skin);
            var themed = card.PreviewTripleForAudit();
            await Task.Delay(160);
            themed.Update(1);
            if (WinUiThemeManager.IsPhantomBlade)
            {
                await Task.Delay(250);
                await Capture("PhantomProgress", themed);
            }
            int feedbackMs = themed.Complete(true);
            Check((feedbackMs == 0) == WinUiThemeManager.IsPhantomBlade, "theme feedback lifetime " + skin);
            await Task.Delay(290);
            Check(!themed.Reaction.ShowingTen && themed.Reaction.IsPlaying == !WinUiThemeManager.IsPhantomBlade,
                "theme exclusive " + skin);
            await Capture("Triple-" + skin, themed);
        }
        CoreSvc.Settings.SkinId = "";
        WinUiThemeManager.NotifySkinChanged();
        card.Item = new DynamicItem { Kind = DynamicKind.Forward, Original = card.Item };
        await Task.Delay(100);
        Check(!ring.IsLoaded, "rebind dismisses floating ring");
        var forward = card.PreviewTripleForAudit();
        forward.Update(.45);
        await Task.Delay(380);
        await Capture("ForwardHold", forward);
        RootGrid.Children.Remove(card);
        await Task.Delay(100);
        Check(!forward.IsLoaded, "unload dismisses floating ring");
        if (Environment.GetEnvironmentVariable("BILITOUCH_BRAND_CLIP") is { Length: > 0 } local)
        {
            SelectNav(0);
            var player = EnsureEmbeddedPlayer();
            EmbeddedPlayerHost.Visibility = Visibility.Visible;
            await Task.Delay(450);
            _brandEnabled = true;
            SetBrandActive(true);
            await player.PlayLocalFileAsync(local, "【翻唱】表情验证", muted: true);
            await Task.Delay(500);
            var mute = (BrandMark)player.FindName("MuteBrand");
            Check(!mute.Busy, "initial mute is silent");
            player.ToggleUserMute();
            Check(!mute.Busy, "unmute is silent");
            player.ToggleUserMute();
            await Task.Delay(380);
            Check(mute.Running, "user mute plays once");
            await Capture("MuteHud", (FrameworkElement)player.FindName("GestureHud"));
            player.ToggleUserMute();
            Check(!mute.Busy, "unmute interrupts reaction");
            var mood = (Viewbox)player.FindName("PlaybackMood");
            Check(mood.Visibility == Visibility.Collapsed, "muted start does not cheer");
            for (int i = 0; i < 65 && mood.Child is not BrandMark { Running: true }; i++) await Task.Delay(100);
            Check(mood.Child is BrandMark { Running: true }, "audible music triggers in title bar");
            await Task.Delay(780);
            await Capture("MusicHeader", (FrameworkElement)player.FindName("PlayerTopBar"));
            await Capture("MusicPlaying", mood);
            await Task.Delay(1800);
            Check(mood.Child is BrandMark { Running: true, Looping: true, Current: BrandClip.Cheer }, "music persists while playing");
            var reactions = (WinUiThemeReactionHost)player.FindName("ThemeReactionHost");
            var hud = (FrameworkElement)player.FindName("GestureHud");
            var like = (FrameworkElement)player.FindName("BtnLike");
            player.ShowTripleResult(false, true);
            Check(!reactions.IsPlaying, "partial triple does not celebrate");
            player.ShowTripleResult(true, false);
            Check(!reactions.IsPlaying, "unchanged triple does not celebrate");
            await Task.Delay(1650);
            player.ShowTripleResult(true, true);
            await Task.Delay(1570);
            Check(!mute.Busy && hud.Visibility == Visibility.Collapsed, "triple has no central message");
            File.AppendAllText(Path.Combine(folder, "brand.txt"), $"host {reactions.ActualWidth} x {reactions.ActualHeight}, like {like.ActualWidth} x {like.ActualHeight} at {like.TransformToVisual(reactions).TransformPoint(default)}\n");
            Check(reactions.ShowingTen, "default player triple shows ten at like button");
            await Capture("TriplePlayer", reactions);
            await Task.Delay(950);
            Check(!reactions.IsPlaying, "ten restores after playback");
            foreach (var (action, target, expected) in new[]
            {
                (WinUiThemeReaction.Like, "BtnLike", BrandClip.Like),
                (WinUiThemeReaction.Coin, "BtnCoin", BrandClip.Money),
                (WinUiThemeReaction.Favorite, "BtnFav", BrandClip.Record)
            })
            {
                Check(reactions.Show(action, (FrameworkElement)player.FindName(target)), "anchor " + target);
                await Task.Delay(480);
                Check(reactions.ActiveClip == expected, "button shows " + expected);
                await Capture("Button-" + expected, reactions.MarkHost!);
                reactions.Clear();
            }
            Check(ActionReaction.Show(like, BrandCue.Dislike), "comment reaction opens");
            await Task.Delay(420);
            var pop = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(like.XamlRoot)
                .FirstOrDefault(p => p.Child is Viewbox { Child: BrandMark { Running: true } });
            Check(pop != null, "comment reaction plays");
            await Capture("CommentDislike", pop!.Child);
            await Task.Delay(860);
            Check(!pop.IsOpen, "reaction closes itself");
            ((FrameworkElement)player.FindName("CommentFloatingChrome")).Visibility = Visibility.Visible;
            var panel = (FrameworkElement)player.FindName("CommentComposerPanel");
            panel.Visibility = Visibility.Visible;
            var input = (TextBox)player.FindName("CommentInput");
            var slot = (Viewbox)player.FindName("TypingSlot");
            await Task.Delay(200);
            input.Focus(FocusState.Programmatic);
            input.Text = "写一条";
            await Task.Delay(300);
            input.Text += "评论";
            await Task.Delay(180);
            Check(slot.Child is BrandMark { Running: true }, "typing plays beside editor");
            var at = slot.TransformToVisual(panel).TransformPoint(default);
            var inputAt = input.TransformToVisual(panel).TransformPoint(default);
            var emote = (FrameworkElement)player.FindName("BtnCommentEmote");
            Check(slot.ActualHeight >= 55 && at.X >= inputAt.X + input.ActualWidth &&
                at.Y + slot.ActualHeight <= emote.TransformToVisual(panel).TransformPoint(default).Y,
                "large typing mark clears the editor and buttons");
            await Capture("TypingComment", panel);
            await Task.Delay(880);
            Check(slot.Child is BrandMark { Busy: false }, "pause stops typing");
            input.Text += "…";
            await Task.Delay(160);
            Check(slot.Child is BrandMark { Running: true }, "typing resumes");
            input.Text = "";
            await Task.Delay(100);
            Check(slot.Child is BrandMark { Busy: false }, "empty stops typing");
            CoreSvc.Settings.SkinEffects = false;
            Check(!ActionReaction.Show(like, BrandCue.Like), "disabled effects suppress popup");
            Check(!reactions.ShowTriple(like), "disabled effects suppress score");
            CoreSvc.Settings.SkinEffects = true;
            _signals = new BrandSignals();
            panel.Visibility = Visibility.Collapsed;
            player.ShowErrorOverlay("无法获取播放地址", "网络请求超时（等待服务器响应超时）");
            await Task.Delay(820);
            var error = (Viewbox)player.FindName("ErrorMood");
            Check(error.Child is BrandMark { Running: true }, "network failure replaces error icon");
            await Capture("Network", error);
            await Capture("NetworkOverlay", (FrameworkElement)player.FindName("ErrorOverlay"));
            await Task.Delay(1100);
            Check(error.Visibility == Visibility.Collapsed && ((FrameworkElement)player.FindName("ErrorGlyph")).Visibility == Visibility.Visible,
                "error glyph restores");
            CloseEmbeddedPlayer();
        }
    }

    private async Task ProbeBrandDomainsAsync(string folder, Action<bool, string> check)
    {
        static async Task Until(Func<bool> ready)
        {
            for (int i = 0; i < 90 && !ready(); i++) await Task.Delay(100);
        }
        bool Held(BrandClip clip) => HomeBrand is { Running: true, Looping: true } && HomeBrand.Current == clip;
        _brandEnabled = true;
        CoreSvc.Settings.BrandMotionMode = BrandMode.Lively;
        CoreSvc.Settings.SkinEffects = true;
        CoreSvc.Settings.SkinId = "";
        SetBrandActive(true);
        await Until(() => !HomeBrand.Busy);
        check(BrandVisible && HomeBrand.Resting, "resident home rail loaded");
        EnterLogoHover(); await Task.Delay(100); ExitLogoHover(); await Task.Delay(650);
        check(!HomeBrand.Busy, "short crossing does not pet");
        EnterLogoHover(); await Until(() => Held(BrandClip.Pat));
        check(Held(BrandClip.Pat), "dwell enters petting");
        int starts = HomeBrand.PlaybackStarts;
        for (int i = 0; i < 14; ++i)
        {
            EnterLogoHover(); SyncBrandDomains(); await Task.Delay(475);
            File.AppendAllText(Path.Combine(folder, "samples.txt"), $"{i} rail={RailBrandVisible} inside={_insideLogo} qualified={_hoverReady} open={_homePage.IsSearchOverlayOpen} clip={HomeBrand.Current} starts={HomeBrand.PlaybackStarts}/{starts} run={HomeBrand.Running} loop={HomeBrand.Looping} active={_brandActive} root={HomeBrand.XamlRoot?.IsHostVisible}\n");
        }
        check(Held(BrandClip.Pat) && HomeBrand.PlaybackStarts == starts, "petting runs >6s with no restart or watchdog");
        OnIslandRecorded(); await Until(() => HomeBrand.Running && HomeBrand.Current == BrandClip.Record);
        check(HomeBrand.Current == BrandClip.Record && !HomeBrand.Looping, "completed island operation preempts ongoing petting");
        await Until(() => Held(BrandClip.Pat));
        check(Held(BrandClip.Pat), "one-shot returns to still-valid petting");
        HomeBrand.Play(BrandClip.Record); ExitLogoHover(); await Until(() => !HomeBrand.Busy);
        check(!HomeBrand.Busy && HomeBrand.Resting, "exited petting never resumes after one-shot");
        _homePage.FocusIslandSearch(); await Task.Delay(220);
        var search = (TextBox)_homePage.FindName("SearchKeywordBox");
        search.Text = "a"; await Until(() => Held(BrandClip.Typing));
        check(Held(BrandClip.Typing), "focused real home search enters typing");
        starts = HomeBrand.PlaybackStarts;
        for (int i = 0; i < 8; ++i) { search.Text += "b"; await Task.Delay(270); }
        check(Held(BrandClip.Typing) && HomeBrand.PlaybackStarts == starts, "successive edits renew domain without restarting");
        await Task.Delay(920);
        check(!HomeBrand.Busy, "quiet search returns to period");
        search.Text += "c"; await Until(() => Held(BrandClip.Typing)); _homePage.CloseSearchOverlay();
        check(!HomeBrand.Busy, "closing active search cancels typing immediately");
        var local = Environment.GetEnvironmentVariable("BILITOUCH_BRAND_CLIP");
        if (string.IsNullOrEmpty(local) || !File.Exists(local)) throw new FileNotFoundException("local AV test fixture required", local);
        var player = EnsureEmbeddedPlayer();
        EmbeddedPlayerHost.Visibility = Visibility.Visible;
        await Task.Delay(500); SetBrandActive(true);
        await player.PlayLocalFileAsync(local, "【翻唱】本地持续域验证", muted: true);
        var mood = (Viewbox)player.FindName("PlaybackMood");
        bool Music() => mood.Visibility == Visibility.Visible && mood.Child is BrandMark { Running: true, Looping: true, Current: BrandClip.Cheer };
        await Task.Delay(3350);
        check(!Music(), "muted local media never enters glowsticks");
        player.ToggleUserMute(); await Until(Music);
        check(Music(), "three seconds of playing non-muted music enters glowsticks");
        var cheer = (BrandMark)mood.Child; starts = cheer.PlaybackStarts;
        await Task.Delay(6300);
        check(Music() && cheer.PlaybackStarts == starts, "music samples sustain one storyboard beyond six seconds");
        _signals = new BrandSignals();
        OnCacheCompleted(); await Until(() => cheer.Running && cheer.Current == BrandClip.Smile);
        check(cheer.Current == BrandClip.Smile && !cheer.Looping, "cache completion can briefly preempt ongoing music");
        await Until(Music); check(Music(), "still-playing music resumes directly after completion signal");
        player.ToggleUserMute();
        check(!Music(), "mute immediately clears cheer");
        player.ToggleUserMute(); await Task.Delay(500);
        check(!Music(), "unmute must qualify again");
        await Until(Music); check(Music(), "unmuted playback re-enters after qualification");
        ((FrameworkElement)player.FindName("CommentFloatingChrome")).Visibility = Visibility.Visible;
        var panel = (FrameworkElement)player.FindName("CommentComposerPanel"); panel.Visibility = Visibility.Visible;
        var input = (TextBox)player.FindName("CommentInput"); var slot = (Viewbox)player.FindName("TypingSlot");
        bool Input() => slot.Child is BrandMark { Running: true, Looping: true, Current: BrandClip.Typing };
        await Task.Delay(200); input.Focus(FocusState.Programmatic); input.Text = "写"; await Until(Input);
        check(Input(), "real comment editor enters typing");
        var typing = (BrandMark)slot.Child; starts = typing.PlaybackStarts;
        for (int i = 0; i < 7; ++i) { input.Text += "字"; await Task.Delay(270); }
        check(Input() && typing.PlaybackStarts == starts, "continuous comment edits keep a single running clip");
        await Task.Delay(920); check(!typing.Busy, "quiet comment exits typing");
        input.Text += "。"; await Until(Input); check(Input(), "new comment edit may re-enter");
        input.Text = ""; await Task.Delay(80); check(!typing.Busy, "empty comment clears immediately");
        CloseEmbeddedPlayer();
        check(!cheer.Busy && !typing.Busy, "player disposal leaves no animation running");
    }
}
