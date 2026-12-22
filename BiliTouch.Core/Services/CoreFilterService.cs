using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using BiliTouch.Models;

namespace BiliTouch.Services;

public sealed record CoreFilterRule(bool IsUp, string Display, string Key, long Mid);

/// <summary>UI 无关的全局列表屏蔽服务（与 SettingsStore 完全兼容）。</summary>
public sealed class CoreFilterService
{
    public static CoreFilterService Instance { get; } = new();
    private const int MaxFilterRules = 500;

    private sealed class FilterSnapshot
    {
        public static readonly FilterSnapshot Empty = new(
            Array.Empty<string>(),
            Array.Empty<string>(),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<long>(),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        public string[] TitleTerms { get; }
        public string[] UpTerms { get; }
        public HashSet<string> UpNames { get; }
        public HashSet<long> UpMids { get; }
        public HashSet<string> TitleSet { get; }
        public bool HasFilter =>
            TitleTerms.Length > 0 || UpTerms.Length > 0 || UpNames.Count > 0 || UpMids.Count > 0 || TitleSet.Count > 0;

        public FilterSnapshot(string[] titleTerms, string[] upTerms, HashSet<string> upNames, HashSet<long> upMids, HashSet<string> titleSet)
        {
            TitleTerms = titleTerms;
            UpTerms = upTerms;
            UpNames = upNames;
            UpMids = upMids;
            TitleSet = titleSet;
        }
    }

    private volatile FilterSnapshot _snapshot = FilterSnapshot.Empty;

    public ObservableCollection<CoreFilterRule> Rules { get; } = new();
    public event Action? Changed;

    public string TitleKeyword
    {
        get => CoreSvc.Settings.FilterTitleKeyword;
        set
        {
            var v = value ?? "";
            if (CoreSvc.Settings.FilterTitleKeyword == v) return;
            CoreSvc.Settings.FilterTitleKeyword = v;
            CoreSvc.Settings.Save();
            Reload();
        }
    }

    public string UpKeyword
    {
        get => CoreSvc.Settings.FilterUpKeyword;
        set
        {
            var v = value ?? "";
            if (CoreSvc.Settings.FilterUpKeyword == v) return;
            CoreSvc.Settings.FilterUpKeyword = v;
            CoreSvc.Settings.Save();
            Reload();
        }
    }

    public bool HasFilter => _snapshot.HasFilter;

    public void Reload()
    {
        var s = CoreSvc.Settings;
        var titleTerms = SplitTerms(s.FilterTitleKeyword);
        var upTerms = SplitTerms(s.FilterUpKeyword);
        var upNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var upMids = new HashSet<long>();
        var titleSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var newRules = new List<CoreFilterRule>();

        List<BlockedUpEntry> upsCopy;
        lock (s.FilterBlockedUps) { upsCopy = new List<BlockedUpEntry>(s.FilterBlockedUps); }
        foreach (var up in upsCopy)
        {
            if (up == null) continue;
            if (!string.IsNullOrWhiteSpace(up.Name)) upNames.Add(up.Name.Trim());
            if (up.Mid > 0) upMids.Add(up.Mid);
            newRules.Add(new CoreFilterRule(true, $"UP: {up.Name}", up.Name ?? "", up.Mid));
        }

        List<string> titlesCopy;
        lock (s.FilterBlockedTitles) { titlesCopy = new List<string>(s.FilterBlockedTitles); }
        foreach (var t in titlesCopy)
        {
            var clean = t?.Trim() ?? "";
            if (clean.Length == 0) continue;
            titleSet.Add(clean);
            newRules.Add(new CoreFilterRule(false, $"标题: {clean}", clean, 0));
        }

        // 原子替换不可变规则快照，读路径 Matches() 零锁且绝不发生并发集合修改异常
        _snapshot = new FilterSnapshot(titleTerms, upTerms, upNames, upMids, titleSet);

        Rules.Clear();
        foreach (var r in newRules) Rules.Add(r);
        Changed?.Invoke();
    }

    public bool Matches(VideoItem item)
    {
        if (item == null) return true;
        var snap = _snapshot;
        if (!snap.HasFilter) return true;
        var title = item.Title ?? "";
        var author = item.Author ?? "";
        if (item.OwnerMid > 0 && snap.UpMids.Contains(item.OwnerMid)) return false;
        if (author.Length > 0 && snap.UpNames.Contains(author.Trim())) return false;
        if (title.Length > 0 && snap.TitleSet.Contains(title.Trim())) return false;

        if (title.Length > 0)
        {
            foreach (var t in snap.TitleTerms)
                if (title.Contains(t, StringComparison.OrdinalIgnoreCase)) return false;
        }
        if (author.Length > 0)
        {
            foreach (var u in snap.UpTerms)
                if (author.Contains(u, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    public void BlockUp(string name, long mid)
    {
        var clean = name?.Trim() ?? "";
        if (clean.Length == 0 && mid <= 0) return;
        var list = CoreSvc.Settings.FilterBlockedUps;
        lock (list)
        {
            if (list.Any(x => (mid > 0 && x.Mid == mid) || (!string.IsNullOrEmpty(clean) && string.Equals(x.Name, clean, StringComparison.OrdinalIgnoreCase))))
                return;
            list.Insert(0, new BlockedUpEntry { Name = clean, Mid = mid });
            if (list.Count > MaxFilterRules) list.RemoveRange(MaxFilterRules, list.Count - MaxFilterRules);
        }
        CoreSvc.Settings.Save();
        Reload();
    }

    public void BlockTitle(string title)
    {
        var clean = title?.Trim() ?? "";
        if (clean.Length == 0) return;
        var list = CoreSvc.Settings.FilterBlockedTitles;
        lock (list)
        {
            if (list.Any(x => string.Equals(x, clean, StringComparison.OrdinalIgnoreCase))) return;
            list.Insert(0, clean);
            if (list.Count > MaxFilterRules) list.RemoveRange(MaxFilterRules, list.Count - MaxFilterRules);
        }
        CoreSvc.Settings.Save();
        Reload();
    }

    public void RemoveRule(CoreFilterRule rule)
    {
        if (rule.IsUp)
        {
            var list = CoreSvc.Settings.FilterBlockedUps;
            lock (list)
            {
                list.RemoveAll(x => (rule.Mid > 0 && x.Mid == rule.Mid) || string.Equals(x.Name, rule.Key, StringComparison.OrdinalIgnoreCase));
            }
        }
        else
        {
            var list = CoreSvc.Settings.FilterBlockedTitles;
            lock (list)
            {
                list.RemoveAll(x => string.Equals(x, rule.Key, StringComparison.OrdinalIgnoreCase));
            }
        }
        CoreSvc.Settings.Save();
        Reload();
    }

    public void ClearAll()
    {
        CoreSvc.Settings.FilterTitleKeyword = "";
        CoreSvc.Settings.FilterUpKeyword = "";
        lock (CoreSvc.Settings.FilterBlockedUps) { CoreSvc.Settings.FilterBlockedUps.Clear(); }
        lock (CoreSvc.Settings.FilterBlockedTitles) { CoreSvc.Settings.FilterBlockedTitles.Clear(); }
        CoreSvc.Settings.Save();
        Reload();
    }

    private static string[] SplitTerms(string? raw) =>
        string.IsNullOrWhiteSpace(raw)
            ? Array.Empty<string>()
            : raw.Split([' ', ',', '，', ';', '；', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
