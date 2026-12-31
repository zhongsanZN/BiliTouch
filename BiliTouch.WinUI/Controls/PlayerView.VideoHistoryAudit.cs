#if WINDOWS
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BiliTouch.Models;
using BiliTouch.Playback;
using BiliTouch.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace BiliTouch.WinUI.Controls;

public sealed partial class PlayerView
{
    internal async Task AuditHistoryAsync(string dir, string clip, Window host, string? first)
    {
        void Check(bool value, string label)
        {
            File.AppendAllText(Path.Combine(dir, "back.txt"), $"{label}: {value}\n");
            if (!value) throw new InvalidOperationException(label);
        }
        async Task Wait(Func<bool> condition, string label)
        {
            for (int i = 0; i < 140 && !condition(); i++) await Task.Delay(100);
            Check(condition(), label);
        }
        void Invoke(Button button)
        {
            var peer = new ButtonAutomationPeer(button);
            ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
        }
        void Back() => Invoke(BtnVideoBack);
        void CheckButton()
        {
            var root = (FrameworkElement)host.Content;
            var pt = BtnVideoBack.TransformToVisual(root).TransformPoint(new(22,22));
            Check(BtnVideoBack.IsEnabled && BtnVideoBack.ActualWidth >= 44 && BtnVideoBack.ActualHeight >= 44 &&
                VisualTreeHelper.FindElementsInHostCoordinates(pt, root, false).Contains(BtnVideoBack), "button enabled + hit");
            var dpi = root.XamlRoot.RasterizationScale;
            var rects = InputNonClientPointerSource.GetForWindowId(host.AppWindow.Id).GetRegionRects(NonClientRegionKind.Caption);
            Check(rects.Length > 0 && !rects.Any(r => pt.X*dpi >= r.X && pt.X*dpi < r.X+r.Width &&
                pt.Y*dpi >= r.Y && pt.Y*dpi < r.Y+r.Height), "caption clear");
        }
        Check(!BtnVideoBack.IsEnabled && BtnVideoBack.IsLoaded, "initial disabled");
        if (first != null)
        {
            await PlayBvidAsync(first);
            await Wait(() => _readyForResume && RelatedStack.Children.Count > 0, "public video and recommendations ready");
            var cid = _activeCid;
            SelectSideTab(UsesDetachedCommentsLayout ? 1 : 0);
            await Task.Delay(450);
            var original = VisibleRecommendations();
            var item = original.Skip(3).First(v => v.Bvid != first && !string.IsNullOrWhiteSpace(v.Bvid));
            RelatedScroll.ChangeView(null, Math.Min(RelatedScroll.ScrollableHeight, 220), null, true);
            await Task.Delay(200);
            var top = RelatedTop;
            Check(RelatedScroll.VerticalOffset > 0, "scrolled recommendation list");
            SeekByUser(TimeSpan.FromSeconds(9));
            await Wait(() => _engine!.Position.TotalSeconds >= 8, "source position");
            var pos = _engine!.Position.TotalSeconds;
            var session = _playbackSessionGen;
            await PlayRecommendationAsync(item, session);
            await Wait(() => _readyForResume && _activeBvid == item.Bvid, "related playback");
            await PlayRecommendationAsync(item, session);
            Check(_videoHistory.Count == 1, "ignore old recommendation");
            CheckButton();
            Back();
            await Wait(() => _activeBvid == first && _activeCid == cid && _readyForResume &&
                Math.Abs(_engine.Position.TotalSeconds - pos) < 3, "return to source part and time");
            await Task.Delay(600);
            Check(!BtnVideoBack.IsEnabled, "history exhausted");
            Check(VisibleRecommendations().SequenceEqual(original, System.Collections.Generic.ReferenceEqualityComparer.Instance),
                "same recommendation objects and order");
            Check(Math.Abs(RelatedTop - top) <= 2, $"restore list position ({top:F1} to {RelatedTop:F1})");
            return;
        }

        // Offline test with synthetic clips, with the same button and player as real playback.
        Directory.CreateDirectory(Path.Combine(dir, "videos"));
        OfflineEntry Sample(string name)
        {
            var entry = new OfflineEntry { Id = name, Bvid = name, Title = name, RootDirectory = dir };
            File.Copy(clip, entry.FilePath);
            return entry;
        }
        var a = Sample("A");
        var b = Sample("B");
        var c = Sample("C");
        await PlayOfflineEntryAsync(a);
        await Wait(() => _readyForResume && _engine!.Position.TotalSeconds > 1.1, "first frame and position");
        VideoItem[] firstList = [new() { Bvid = "B", Title = "B" }, new() { Bvid = "C", Title = "C" }];
        BindRelatedItems(firstList, _playbackSessionGen);
        RememberCurrentVideo();
        await PlayOfflineInPlaceAsync(b);
        await Wait(() => _readyForResume, "second frame");
        BindRelatedItems([firstList[1]], _playbackSessionGen);
        ApplyEndMode(2, persist: false);
        RememberCurrentVideo();
        await PlayOfflineInPlaceAsync(c);
        await Wait(() => _readyForResume, "third frame");
        ApplyEndMode(0, persist: false);
        CheckButton();
        Check(BtnEmbeddedBack.Visibility == Visibility.Visible &&
            BtnEmbeddedBack.TransformToVisual(this).TransformPoint(default).X >
            BtnVideoBack.TransformToVisual(this).TransformPoint(default).X + 43, "separate home button");
        Back();
        await Wait(() => _activeBvid == "B" && _readyForResume, "C to B");
        Check(_videoHistory.Count == 1 && BtnVideoBack.IsEnabled, "one left");
        Check(VisibleRecommendations().Single() == firstList[1], "B list restored");
        Check(!_autoPlayNext && !_engine!.IsLooping, "B end mode restored despite changed mode in C");

        // Temporarily remove only our own synthetic clip, then retry through the actual error button.
        // No external URL or account is used in this offline scenario.
        var savedReturn = _videoHistory.Peek(CurrentAccountVersion, _playbackSessionGen)!;
        var parked = a.FilePath + ".audit-unavailable";
        File.Move(a.FilePath, parked);
        try
        {
            Back();
            await Wait(() => ErrorOverlay.Visibility == Visibility.Visible, "missing return file shows retry");
            Check(ReferenceEquals(PendingVideoReturn, savedReturn) && _videoHistory.Count == 1 &&
                BtnVideoBack.IsEnabled, "failed Back retains exact snapshot");
        }
        finally { File.Move(parked, a.FilePath); }
        Invoke(BtnErrorRetry);
        await Wait(() => _activeBvid == "A" && _readyForResume && _engine!.Position.TotalSeconds >= 1, "retry B to A");
        Check(Math.Abs(_engine!.Position.TotalSeconds - savedReturn.Position) < 2, "retry restored saved position");
        Check(!BtnVideoBack.IsEnabled, "history exhausted");
        Check(VisibleRecommendations().SequenceEqual(firstList), "A list restored");
        RememberCurrentVideo();
        await PlayLocalFileAsync(clip, muted: true);
        Check(_videoHistory.Count == 0 && !BtnVideoBack.IsEnabled, "new external playback clears history");
    }
}
#endif
