using System.IO;
using System.Text.Json;
using BiliTouch.Services;

internal static class V051FeedbackTests
{
    public static void Run(Action<bool,string> check)
    {
        foreach (int flags in new[] { 0, 1, 2, 3, 22, 23, 54, 55 })
        {
            var parsed = FavoriteAccess.Read(JsonSerializer.SerializeToElement(new { attr = flags }));
            check(parsed.Privacy == (flags % 2) && parsed.IsProtected == (flags % 4 < 2), $"folder flags {flags}");
        }
        foreach (string json in new [] { "{}", "{\"attr\":-1}", "{\"attr\":2,\"privacy\":1}", "{\"attr\":null}" })
        {
            using var doc = JsonDocument.Parse(json);
            check(FavoriteAccess.Read(doc.RootElement) == new FavoriteAccess(-1,true), $"folder read only {json}");
        }
        var feed = JsonSerializer.SerializeToElement(new { items = new object[] {
            new { id = 1, item = new { uri = "https://www.bilibili.com/video/BV1xx1234567#reply456", native_uri = "bilibili://video/7?comment_root_id=123&comment_secondary_id=456" } },
            new { id = 2, item = new { uri = "https://t.bilibili.com/7#reply999" } },
            new { id = 3, item = new { type = "video", source_id = 765 } },
            new { id = 4, item = new { type = "reply", source_id = "99999999999" } }
        }});
        var notices = ApiClient.ParseMessageNotifications(feed, "like");
        check(notices[0].RootReplyId == 123 && notices[0].ReplyId == 456, "nested link and root");
        check(notices[1].ReplyId == 999, "dynamic comment anchor");
        check(notices[2].ReplyId == 0, "video like is not a comment");
        check(notices[3].ReplyId == 99999999999, "64-bit comment source");
        var thread = JsonSerializer.SerializeToElement(new { replies = new[] {
            new { rpid = 123, content = new { message = "root" }, replies = new[] {
                new { rpid = 456, content = new { message = "child" } } } }
        }});
        check(ApiClient.ParseNoticeThread(thread, 456)?.PreviewReplies.FirstOrDefault()?.Rpid == 456, "selected child");
        check(ApiClient.ParseNoticeThread(thread, 123)?.Rpid == 123, "selected root");
        check(ApiClient.ParseNoticeThread(thread, 987) == null, "never focus unrelated thread");
        var parent = thread.GetProperty("replies")[0];
        var deep = JsonSerializer.SerializeToElement(new { rpid = 789, root = 123, content = new { message = "later" } });
        var found = ApiClient.AssembleNoticeThread(parent, deep, 789);
        check(found?.Rpid == 123 && found.Replies.Count == 2 && found.PreviewReplies.Single().Rpid == 789, "reply beyond first page");
        check(ApiClient.AssembleNoticeThread(parent, null, 456)?.Replies.Count == 1, "no duplicate reply");
        check(ApiClient.AssembleNoticeThread(parent, deep, 456) == null, "ignore wrong target id");
        var other = JsonSerializer.SerializeToElement(new { rpid = 234 });
        check(ApiClient.AssembleNoticeThread(other, deep, 789) == null, "no cross-thread merge");
        check(PlaybackProgress.CanReport(true, 123, 456, "7", "7"), "current playback");
        check(!PlaybackProgress.CanReport(false, 123, 456, "7", "7"), "stale frame during part change");
        check(!PlaybackProgress.CanReport(true, 123, 456, "7", "8"), "account changed");
        check(!PlaybackProgress.CanReport(true, 123, 456, null, null), "logged out");
        check(!PlaybackProgress.CanReport(true, 123, 0, "7", "7"), "missing cid");
        check(PlaybackProgress.CanResume(60000, 120, 2), "resume from 01:00");
        check(!PlaybackProgress.CanResume(-1, 120, 0), "completed");
        check(!PlaybackProgress.CanResume(2000, 120, 0), "near start");
        check(!PlaybackProgress.CanResume(111000, 120, 2), "near end");
        check(!PlaybackProgress.CanResume(60000, 120, 9), "late response");
        check(!PlaybackProgress.CanResume(60000, double.NaN, 2), "unknown duration");
        TestProfiles(check);
    }

    private static void TestProfiles(Action<bool,string> check)
    {
        var prop = typeof(AppPaths).GetProperty(nameof(AppPaths.DataDir))!;
        var original = AppPaths.DataDir;
        var root = Directory.CreateTempSubdirectory("BiliTouch-v051-");
        try
        {
            var dir = root.FullName;
            prop.SetValue(null, dir);
            string config = Path.Combine(dir, "settings.json");
            var state = Path.Combine(dir, "migration-state.json");
            File.WriteAllText(config, "{\"PlayerTouchpadWebStyle\":true}");
            using (File.Open(config, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var failed = MigrationBackupService.RunStartupMigrationCheck("0.5.1");
                check(failed.CreatedBackup == null && !File.Exists(state), "failed copy is not a successful migration");
            }
            check(MigrationBackupService.ListBackups().Count == 0, "incomplete snapshots not offered");
            check(MigrationBackupService.RunStartupMigrationCheck("0.5.1").CreatedBackup != null, "backup retry");
            File.WriteAllText(state, "{");
            MigrationBackupService.RunStartupMigrationCheck("0.5.1");
            check(root.GetFiles("migration-state.json.damaged*").Length == 1, "preserve damaged state");
            var settings = new SettingsStore();
            settings.Load();
            check(settings.PlayerTouchpadWebStyle && settings.HoldToSpeed == false && settings.VolumeWheelStep == 5, "old web controls retained");
            settings.LibraryPins = 3;
            settings.HoldToSpeed = true;
            settings.VolumeWheelStep = 2;
            settings.ReverseVolumeWheel = true;
            settings.ResumeMode = 1;
            settings.PlayEndMode = 2;
            settings.Flush();
            var loaded = new SettingsStore();
            loaded.Load();
            check(loaded.LibraryPins == 3 && loaded.HoldToSpeed == true && loaded.PlayerTouchpadWebStyle, "pins and independent long press persist");
            check(loaded.ReverseVolumeWheel && loaded.VolumeWheelStep == 2 && loaded.ResumeMode == 1 && loaded.PlayEndMode == 2, "playback settings roundtrip");
            File.WriteAllText(config, "{\"LibraryPins\":8,\"VolumeWheelStep\":900,\"ResumeMode\":8,\"PlayEndMode\":99}");
            loaded.Load();
            check(loaded.LibraryPins == 0 && loaded.VolumeWheelStep == 5 && loaded.ResumeMode == 0 && loaded.PlayEndMode == 0, "sanitize invalid preferences");
            loaded.Flush();
        }
        finally
        {
            prop.SetValue(null, original);
            root.Delete(recursive:true);
        }
    }
}
