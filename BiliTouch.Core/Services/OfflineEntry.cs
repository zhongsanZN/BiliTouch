using System;
using System.IO;
using System.Text.Json.Serialization;
using BiliTouch.Helpers;
using BiliTouch.ViewModels;

namespace BiliTouch.Services;

public enum OfflineState { Queued, Downloading, Paused, Failed, Completed }

public sealed class OfflineEntry : ObservableObject
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Bvid { get; set; } = "";
    public long Cid { get; set; }
    public string Title { get; set; } = "";
    public string PartTitle { get; set; } = "";
    public int Page { get; set; } = 1;
    public string Author { get; set; } = "";
    public string ImportSource { get; set; } = "";
    public string CoverUrl { get; set; } = "";
    public string RootDirectory { get; set; } = "";
    public int Quality { get; set; } = 64;
    public int RequestedQuality { get; set; } = 64;
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.Now;
    public OfflineState State { get; set; }
    public long Done { get; set; }
    public long Total { get; set; }
    public string Error { get; set; } = "";
    [JsonIgnore] public bool IsExternalClientCache { get; set; }
    [JsonIgnore] public string ExternalDirectory { get; set; } = "";
    [JsonIgnore] public string ExternalDirectMediaPath { get; set; } = "";
    [JsonIgnore] public string ExternalVideoPath { get; set; } = "";
    [JsonIgnore] public string ExternalAudioPath { get; set; } = "";
    [JsonIgnore] public string ExternalCoverPath { get; set; } = "";
    [JsonIgnore] public string ExternalGroupKey { get; set; } = "";
    [JsonIgnore] public string ExternalGroupTitle { get; set; } = "";
    [JsonIgnore] public string ExternalGroupCoverPath { get; set; } = "";
    [JsonIgnore] public string ExternalGroupCoverUrl { get; set; } = "";
    [JsonIgnore] public int DurationSeconds { get; set; }
    [JsonIgnore] public string GroupKey => ExternalGroupKey.Length > 0 ? ExternalGroupKey : (Bvid.Length > 0 ? $"bvid:{Bvid}" : $"id:{Id}");
    [JsonIgnore] public string GroupTitle => ExternalGroupTitle.Length > 0 ? ExternalGroupTitle : Title;
    [JsonIgnore] public string GroupCover => File.Exists(ExternalGroupCoverPath) ? ExternalGroupCoverPath : (!string.IsNullOrWhiteSpace(ExternalGroupCoverUrl) ? ExternalGroupCoverUrl : Cover);
    [JsonIgnore] public string DisplayPartTitle => PartTitle.Length > 0 ? PartTitle : Title;
    [JsonIgnore] public string DurationText => DurationSeconds <= 0 ? "" : TimeSpan.FromSeconds(DurationSeconds) is { TotalHours: >= 1 } ts ? ts.ToString(@"h\:mm\:ss") : TimeSpan.FromSeconds(DurationSeconds).ToString(@"mm\:ss");
    [JsonIgnore] public string FilePath => IsExternalClientCache && ExternalDirectMediaPath.Length > 0 ? ExternalDirectMediaPath : Path.Combine(RootDirectory, "videos", Id + ".mp4");
    [JsonIgnore] public string PartPath => FilePath + ".part";
    [JsonIgnore] public string CoverPath => Path.Combine(RootDirectory, "covers", Id + ".jpg");
    [JsonIgnore] public string Cover => File.Exists(ExternalCoverPath) ? ExternalCoverPath : (File.Exists(CoverPath) ? CoverPath : CoverUrl);
    [JsonIgnore] public bool HasPlayableMedia => IsExternalClientCache ? (ExternalDirectMediaPath.Length > 0 ? File.Exists(ExternalDirectMediaPath) : File.Exists(ExternalVideoPath)) : File.Exists(FilePath);
    [JsonIgnore] public double Percent => Total > 0 ? Math.Clamp(Done * 100.0 / Total, 0, 100) : 0;
    [JsonIgnore] public bool IsComplete => State == OfflineState.Completed;
    [JsonIgnore] public bool IsSelected { get => _selected; set => SetProperty(ref _selected, value); }
    private bool _selected;
    [JsonIgnore] public string QualityText
    {
        get
        {
            if (ImportSource.Length > 0) return "本地导入";
            var q = Quality switch
            {
                >= 120 => "4K",
                >= 116 => "1080P 60帧",
                >= 112 => "1080P+",
                >= 80 => "1080P",
                >= 64 => "720P",
                >= 32 => "480P",
                _ => "360P"
            };
            return IsExternalClientCache ? $"{q} · B站客户端缓存" : q;
        }
    }
    [JsonIgnore] public string ActionText => State is OfflineState.Downloading or OfflineState.Queued ? "暂停" : State == OfflineState.Completed ? "播放" : State == OfflineState.Failed ? "重试" : "继续";
    [JsonIgnore] public string StatusText => State switch
    {
        OfflineState.Completed => $"{(IsExternalClientCache ? "客户端缓存" : "已缓存")} · {ByteSize.Format(Done)}",
        OfflineState.Downloading => Total > 0 ? $"正在缓存 {Percent:0}% · {ByteSize.Format(Done)} / {ByteSize.Format(Total)}" : $"正在缓存 · {ByteSize.Format(Done)}",
        OfflineState.Queued => "等待缓存",
        OfflineState.Paused => $"已暂停 · {ByteSize.Format(Done)}",
        _ => "缓存失败 · " + Error
    };
    public void Notify() { foreach (var p in new[] { nameof(State), nameof(Done), nameof(Total), nameof(Percent), nameof(IsComplete), nameof(StatusText), nameof(ActionText), nameof(Cover), nameof(QualityText) }) OnPropertyChanged(p); }
}
