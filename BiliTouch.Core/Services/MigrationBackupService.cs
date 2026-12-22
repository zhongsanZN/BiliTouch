using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BiliTouch.Helpers;

namespace BiliTouch.Services;

public sealed class MigrationBackupInfo
{
    public string BackupId { get; set; } = "";
    public string SourceVersion { get; set; } = "";
    public string TargetVersion { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public string Reason { get; set; } = "";
    public bool IsPreMigrationBackup { get; set; }
    public List<string> Files { get; set; } = new();
    public long TotalBytes { get; set; }

    public string DisplayTitle =>
        $"{(IsPreMigrationBackup ? "[升级前自动备份] " : "")}{CreatedAt.LocalDateTime:yyyy-MM-dd HH:mm:ss} · {Reason} ({Files.Count} 个文件, {ByteSize.Format(TotalBytes)})";
}

public sealed class MigrationStateRecord
{
    public string LastLaunchedVersion { get; set; } = "";
    public string MigratedFromVersion { get; set; } = "";
    public DateTimeOffset? MigratedTo040At { get; set; }
    public string Pre040BackupId { get; set; } = "";
    public string MigrationPromptDismissedForVersion { get; set; } = "";
}

public sealed record StartupMigrationResult(
    bool UpgradedTo040,
    bool ShouldShowMigrationPrompt,
    MigrationBackupInfo? CreatedBackup,
    string PreviousVersionHint);

/// <summary>
/// v0.4.0 重大跨版本架构升级的迁移状态、自动备份与配置还原服务：
/// - 首次从 0.3.x 升级进入 0.4.0 时，在 Settings.Load() 写入任何新字段之前自动完整备份全部用户 .json 数据；
/// - 支持随时手动创建快照、列出全部历史备份、回退安装旧版本前自动/手动一键还原配置（还原前自动二次兜底备份）。
/// </summary>
public static class MigrationBackupService
{
    private const string StateFileName = "migration-state.json";
    private const string ManifestFileName = "backup-manifest.json";
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static string BackupsRootDir => Path.Combine(AppPaths.DataDir, "backups");
    private static string StateFilePath => Path.Combine(AppPaths.DataDir, StateFileName);

    public static StartupMigrationResult LastStartupResult { get; private set; } =
        new(false, false, null, "");

    /// <summary>
    /// 在 App.OnLaunched 中 AppPaths.Init() 之后、CoreSvc.Settings.Load() 之前调用：
    /// 若检测到已有 0.3.x 用户配置且尚未完成 0.4.0 升级备份，立即无损快照备份全部配置文件。
    /// </summary>
    public static StartupMigrationResult RunStartupMigrationCheck(string currentVersionText, bool skipBackupAndPrompt = false)
    {
        if (skipBackupAndPrompt || string.IsNullOrWhiteSpace(AppPaths.DataDir))
        {
            LastStartupResult = new(false, false, null, "");
            return LastStartupResult;
        }

        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            var state = LoadState();
            var currentVer = ParseVersionOrDefault(currentVersionText);
            var knownVersion = CoreUpdateService.TryParseSemVer(state.LastLaunchedVersion, out var lastVer, out _);
            var existingUserFiles = EnumerateUserDataFiles().ToList();
            var hasExistingUserConfig = existingUserFiles.Any(f =>
            {
                var name = Path.GetFileName(f);
                return name.Equals("settings.json", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("session.json", StringComparison.OrdinalIgnoreCase);
            });

            // WPF builds predate migration-state.json. An existing snapshot or
            // a recorded migration must never re-arm the warning on a later update.
            var boundary = new Version(0, 4, 0);
            var legacyProfile = knownVersion ? lastVer < boundary :
                !File.Exists(StateFilePath) && hasExistingUserConfig && GetLatestPreMigrationBackup() == null;
            var isCrossingInto040 = currentVer >= boundary && hasExistingUserConfig && legacyProfile
                && state.MigratedTo040At == null && string.IsNullOrWhiteSpace(state.Pre040BackupId)
                && string.IsNullOrWhiteSpace(state.MigrationPromptDismissedForVersion);

            MigrationBackupInfo? createdBackup = null;
            var prevHint = string.IsNullOrWhiteSpace(state.LastLaunchedVersion) ? "0.3.x" : state.LastLaunchedVersion;

            if (isCrossingInto040)
            {
                createdBackup = CreateBackup(
                    reason: $"升级至 v{currentVersionText} 前自动备份",
                    sourceVersion: prevHint,
                    targetVersion: currentVersionText,
                    isPreMigration: true,
                    customPrefix: "pre-0.4.0",
                    flushCurrentSettings: false);
                if (createdBackup == null) throw new IOException("未能创建升级前备份");
                state.Pre040BackupId = createdBackup.BackupId;
                state.MigratedFromVersion = prevHint;
                state.MigratedTo040At = DateTimeOffset.Now;
            }

            state.LastLaunchedVersion = currentVersionText;
            SaveState(state);

            LastStartupResult = new StartupMigrationResult(isCrossingInto040, isCrossingInto040, createdBackup, prevHint);
            return LastStartupResult;
        }
        catch (Exception ex)
        {
            CoreHost.ReportError(ex);
            LastStartupResult = new(false, false, null, "");
            return LastStartupResult;
        }
    }

    public static void MarkMigrationPromptDismissed(string currentVersionText)
    {
        try
        {
            var state = LoadState();
            state.MigrationPromptDismissedForVersion = currentVersionText;
            SaveState(state);
            LastStartupResult = LastStartupResult with { ShouldShowMigrationPrompt = false };
        }
        catch (Exception ex)
        {
            CoreHost.ReportError(ex);
        }
    }

    public static MigrationBackupInfo? CreateBackup(
        string reason,
        string sourceVersion,
        string targetVersion = "",
        bool isPreMigration = false,
        string? customPrefix = null,
        bool flushCurrentSettings = true)
    {
        if (string.IsNullOrWhiteSpace(AppPaths.DataDir) || !Directory.Exists(AppPaths.DataDir))
            return null;

        // 备份前先刷盘（仅限非启动早期预迁移场景，避免在 Settings.Load 前把默认值写覆盖旧配置）
        if (flushCurrentSettings)
        {
            try { SettingsStore.Instance.Flush(); } catch { }
            try { DynamicSeenStore.Flush(); } catch { }
        }

        var files = EnumerateUserDataFiles().ToList();
        var prefix = string.IsNullOrWhiteSpace(customPrefix)
            ? (isPreMigration ? "pre-0.4.0" : "manual")
            : customPrefix;
        var backupId = $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss}";
        var backupDir = Path.Combine(BackupsRootDir, backupId);

        // 防止同一秒连续点击重名
        var suffix = 1;
        while (Directory.Exists(backupDir))
        {
            backupId = $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss}-{suffix++}";
            backupDir = Path.Combine(BackupsRootDir, backupId);
        }

        Directory.CreateDirectory(backupDir);
        var marker = Path.Combine(backupDir, ".incomplete");
        File.WriteAllText(marker, "");
        var copiedNames = new List<string>();
        long totalBytes = 0;

        foreach (var src in files)
        {
            var name = Path.GetFileName(src);
            var dst = Path.Combine(backupDir, name);
            File.Copy(src, dst, overwrite: true);
            copiedNames.Add(name);
            totalBytes += new FileInfo(dst).Length;
        }

        var info = new MigrationBackupInfo
        {
            BackupId = backupId,
            SourceVersion = sourceVersion,
            TargetVersion = targetVersion,
            CreatedAt = DateTimeOffset.Now,
            Reason = reason,
            IsPreMigrationBackup = isPreMigration,
            Files = copiedNames,
            TotalBytes = totalBytes
        };

        AtomicFile.WriteAllText(Path.Combine(backupDir, ManifestFileName), JsonSerializer.Serialize(info, JsonOpts));
        File.Delete(marker);
        return info;
    }

    public static List<MigrationBackupInfo> ListBackups()
    {
        var result = new List<MigrationBackupInfo>();
        if (string.IsNullOrWhiteSpace(AppPaths.DataDir) || !Directory.Exists(BackupsRootDir))
            return result;

        foreach (var dir in Directory.GetDirectories(BackupsRootDir))
        {
            if (File.Exists(Path.Combine(dir, ".incomplete"))) continue;
            var manifestPath = Path.Combine(dir, ManifestFileName);
            try
            {
                if (File.Exists(manifestPath))
                {
                    var info = JsonSerializer.Deserialize<MigrationBackupInfo>(File.ReadAllText(manifestPath));
                    if (info != null && !string.IsNullOrWhiteSpace(info.BackupId))
                    {
                        result.Add(info);
                        continue;
                    }
                }
                // 兼容手动放入的无 manifest 目录
                var jsons = Directory.GetFiles(dir, "*.json").Select(Path.GetFileName).Where(n => !string.IsNullOrEmpty(n)).Cast<string>().ToList();
                if (jsons.Count > 0)
                {
                    var di = new DirectoryInfo(dir);
                    result.Add(new MigrationBackupInfo
                    {
                        BackupId = di.Name,
                        CreatedAt = di.CreationTime,
                        Reason = "本地配置快照",
                        IsPreMigrationBackup = di.Name.StartsWith("pre-0.4.0", StringComparison.OrdinalIgnoreCase),
                        Files = jsons,
                        TotalBytes = jsons.Sum(f => new FileInfo(Path.Combine(dir, f)).Length)
                    });
                }
            }
            catch { }
        }

        return result.OrderByDescending(b => b.CreatedAt).ToList();
    }

    public static MigrationBackupInfo? GetLatestPreMigrationBackup()
    {
        var state = LoadState();
        var byState = FindBackupById(state.Pre040BackupId);
        if (byState != null) return byState;
        return ListBackups().FirstOrDefault(b => b.IsPreMigrationBackup);
    }

    public static (bool ok, int restoredFiles, string message) RestoreBackup(
        string backupId,
        string currentVersionText,
        bool createSafetyBackup = true)
    {
        if (string.IsNullOrWhiteSpace(backupId))
            return (false, 0, "未指定要还原的备份快照");

        var backupDir = Path.Combine(BackupsRootDir, backupId);
        if (!Directory.Exists(backupDir))
            return (false, 0, $"备份目录不存在：{backupId}");
        if (File.Exists(Path.Combine(backupDir, ".incomplete")))
            return (false, 0, "该备份未完成，请选择其他快照");

        try
        {
            // 还原前先自动留存一份安全快照，保证永不可逆丢失（若调用方刚建过 pre-rollback 保护快照则可跳过重复创建）
            if (createSafetyBackup)
            {
                if (CreateBackup($"还原 {backupId} 前自动保护", currentVersionText, "", isPreMigration: false, customPrefix: "pre-restore") == null)
                    return (false, 0, "未能创建安全快照，已取消还原");
            }

            var restored = 0;
            SettingsStore.Instance.ExecuteWithDiskLock(() =>
            {
                foreach (var src in Directory.GetFiles(backupDir, "*.json"))
                {
                    var name = Path.GetFileName(src);
                    if (name.Equals(ManifestFileName, StringComparison.OrdinalIgnoreCase)
                        || name.Equals(StateFileName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var dst = Path.Combine(AppPaths.DataDir, name);
                    var bytes = File.ReadAllBytes(src);
                    AtomicFile.WriteAllBytes(dst, bytes);
                    restored++;
                }
            }, discardPendingWrite: true);

            return restored > 0
                ? (true, restored, $"已还原 {restored} 个配置文件（原状态已另存为保护备份）")
                : (false, 0, "该备份快照中没有可还原的配置文件");
        }
        catch (Exception ex)
        {
            CoreHost.ReportError(ex);
            return (false, 0, "还原失败：" + ex.Message);
        }
    }

    public static MigrationBackupInfo? FindBackupById(string? backupId)
    {
        if (string.IsNullOrWhiteSpace(backupId)) return null;
        return ListBackups().FirstOrDefault(b => string.Equals(b.BackupId, backupId, StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> EnumerateUserDataFiles()
    {
        if (!Directory.Exists(AppPaths.DataDir)) yield break;
        foreach (var path in Directory.GetFiles(AppPaths.DataDir, "*.json", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(path);
            if (name.Equals(StateFileName, StringComparison.OrdinalIgnoreCase)) continue;
            yield return path;
        }
    }

    private static MigrationStateRecord LoadState()
    {
        try
        {
            if (File.Exists(StateFilePath))
                return JsonSerializer.Deserialize<MigrationStateRecord>(File.ReadAllText(StateFilePath)) ?? throw new JsonException();
        }
        catch (JsonException)
        {
            var damaged = StateFilePath + ".damaged";
            if (!File.Exists(damaged)) File.Copy(StateFilePath, damaged);
            else if (File.ReadAllText(damaged) != File.ReadAllText(StateFilePath))
                File.Copy(StateFilePath, damaged + $"-{Guid.NewGuid():N}");
        }
        catch (IOException ex) { CoreHost.ReportError(ex); }
        catch (UnauthorizedAccessException ex) { CoreHost.ReportError(ex); }
        return new MigrationStateRecord();
    }

    private static void SaveState(MigrationStateRecord state)
    {
        AtomicFile.WriteAllText(StateFilePath, JsonSerializer.Serialize(state, JsonOpts));
    }

    private static Version ParseVersionOrDefault(string? raw)
        => CoreUpdateService.TryParseSemVer(raw, out var v, out _) ? v : new Version(0, 0, 0);
}
