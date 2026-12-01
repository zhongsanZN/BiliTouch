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

    private string[] _titleTerms = Array.Empty<string>();
    private string[] _upTerms = Array.Empty<string>();
    private readonly HashSet<string> _upNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<long> _upMids = new();
    private readonly HashSet<string> _titleSet = new(StringComparer.OrdinalIgnoreCase);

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

    public bool HasFilter =>
        _titleTerms.Length > 0 || _upTerms.Length > 0 || _upNames.Count > 0 || _upMids.Count > 0 || _titleSet.Count > 0;

    public void Reload()
    {
        var s = CoreSvc.Settings;
        _titleTerms = SplitTerms(s.FilterTitleKeyword);
        _upTerms = SplitTerms(s.FilterUpKeyword);
        _upNames.Clear();
        _upMids.Clear();
        _titleSet.Clear();
        Rules.Clear();

        foreach (var up in s.FilterBlockedUps)
        {
            if (!string.IsNullOrWhiteSpace(up.Name)) _upNames.Add(up.Name.Trim());
            if (up.Mid > 0) _upMids.Add(up.Mid);
            Rules.Add(new CoreFilterRule(true, $"UP: {up.Name}", up.Name, up.Mid));
        }

        foreach (var t in s.FilterBlockedTitles)
        {
            var clean = t.Trim();
            if (clean.Length == 0) continue;
            _titleSet.Add(clean);
            Rules.Add(new CoreFilterRule(false, $"标题: {clean}", clean, 0));
        }

        Changed?.Invoke();
    }

    public bool Matches(VideoItem item)
    {
        if (!HasFilter) return true;
        if (item.OwnerMid > 0 && _upMids.Contains(item.OwnerMid)) return false;
        if (!string.IsNullOrEmpty(item.Author) && _upNames.Contains(item.Author.Trim())) return false;
        if (!string.IsNullOrEmpty(item.Title) && _titleSet.Contains(item.Title.Trim())) return false;

        foreach (var t in _titleTerms)
            if (item.Title.Contains(t, StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var u in _upTerms)
            if (item.Author.Contains(u, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    public void BlockUp(string name, long mid)
    {
        var clean = name?.Trim() ?? "";
        if (clean.Length == 0 && mid <= 0) return;
        var list = CoreSvc.Settings.FilterBlockedUps;
        if (list.Any(x => (mid > 0 && x.Mid == mid) || (!string.IsNullOrEmpty(clean) && string.Equals(x.Name, clean, StringComparison.OrdinalIgnoreCase))))
            return;
        list.Insert(0, new BlockedUpEntry { Name = clean, Mid = mid });
        CoreSvc.Settings.Save();
        Reload();
    }

    public void BlockTitle(string title)
    {
        var clean = title?.Trim() ?? "";
        if (clean.Length == 0) return;
        var list = CoreSvc.Settings.FilterBlockedTitles;
        if (list.Any(x => string.Equals(x, clean, StringComparison.OrdinalIgnoreCase))) return;
        list.Insert(0, clean);
        CoreSvc.Settings.Save();
        Reload();
    }

    public void RemoveRule(CoreFilterRule rule)
    {
        if (rule.IsUp)
            CoreSvc.Settings.FilterBlockedUps.RemoveAll(x => (rule.Mid > 0 && x.Mid == rule.Mid) || string.Equals(x.Name, rule.Key, StringComparison.OrdinalIgnoreCase));
        else
            CoreSvc.Settings.FilterBlockedTitles.RemoveAll(x => string.Equals(x, rule.Key, StringComparison.OrdinalIgnoreCase));
        CoreSvc.Settings.Save();
        Reload();
    }

    public void ClearAll()
    {
        CoreSvc.Settings.FilterTitleKeyword = "";
        CoreSvc.Settings.FilterUpKeyword = "";
        CoreSvc.Settings.FilterBlockedUps.Clear();
        CoreSvc.Settings.FilterBlockedTitles.Clear();
        CoreSvc.Settings.Save();
        Reload();
    }

    private static string[] SplitTerms(string? raw) =>
        string.IsNullOrWhiteSpace(raw)
            ? Array.Empty<string>()
            : raw.Split([' ', ',', '，', ';', '；', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
