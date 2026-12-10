using Lookin.Core.Models;

namespace Lookin.Monitor.Contracts;

public enum AlertSeverity
{
    Info = 0,
    Warning = 1,
    Critical = 2
}

public enum AlertType
{
    LowDiskSpace = 0,
    RapidGrowth = 1,
    OldFilesInWatchedFolder = 2,
    FolderSizeExceeded = 3,
    TempAndRecycleBloat = 4
}

public sealed record WatchRule(
    string Id,
    string Name,
    string FolderPath,
    int MaxAgeDays,
    long MinFileSizeBytes,
    string[] ExtensionFilters,
    long? FolderMaxTotalBytes,
    bool IsEnabled,
    bool IsBuiltIn);

public sealed record WatchMatchItem(
    string FullPath,
    string Name,
    long SizeBytes,
    DateTimeOffset LastModifiedAt,
    DateTimeOffset CreatedAt,
    int AgeDays);

public sealed record DiskAlert(
    string Id,
    AlertType Type,
    AlertSeverity Severity,
    string Title,
    string Message,
    string TargetPath,
    long ImpactBytes,
    DateTimeOffset CreatedAt,
    bool IsAcknowledged,
    IReadOnlyList<WatchMatchItem> MatchedItems);

public sealed record DriveThresholdSettings(
    double WarningFreePercent = 15.0,
    double CriticalFreePercent = 7.0,
    long WarningFreeBytes = 35L * 1024 * 1024 * 1024,
    long CriticalFreeBytes = 15L * 1024 * 1024 * 1024,
    long RapidGrowthThresholdBytes = 5L * 1024 * 1024 * 1024);

public sealed record MonitorSettings(
    bool StartWithWindows = false,
    bool MinimizeToTrayOnClose = true,
    bool EnableToastNotifications = true,
    int DiskCheckIntervalMinutes = 5,
    int FolderWatchIntervalMinutes = 30,
    int AutoFullScanIntervalHours = 24,
    bool DefaultDeleteToRecycleBin = true,
    DriveThresholdSettings Thresholds = null!)
{
    public DriveThresholdSettings Thresholds { get; init; } = Thresholds ?? new DriveThresholdSettings();

    /// <summary>Cor de destaque do tema monocromático (#RRGGBB). Branco por padrão.</summary>
    public string AccentColorHex { get; init; } = "#FFFFFF";
}

public sealed record DriveSnapshotRecord(
    long Id,
    string DriveLetter,
    DateTimeOffset CapturedAt,
    long TotalBytes,
    long UsedBytes,
    long FreeBytes,
    long AccountedBytes,
    long ProtectedGapBytes);

public sealed record FolderGrowthDelta(
    string FolderPath,
    long PreviousBytes,
    long CurrentBytes,
    long DeltaBytes,
    DateTimeOffset PreviousCapturedAt,
    DateTimeOffset CurrentCapturedAt);

public interface ILookinDatabase
{
    Task InitializeAsync(CancellationToken ct = default);
    Task SaveScanSnapshotAsync(ScanResult scanResult, CancellationToken ct = default);
    Task<IReadOnlyList<DriveSnapshotRecord>> GetDriveHistoryAsync(string driveLetter, int maxEntries = 60, CancellationToken ct = default);
    Task<IReadOnlyList<FolderGrowthDelta>> GetRecentGrowthAsync(string driveLetter, int topCount = 25, CancellationToken ct = default);

    Task<IReadOnlyList<WatchRule>> GetWatchRulesAsync(CancellationToken ct = default);
    Task UpsertWatchRuleAsync(WatchRule rule, CancellationToken ct = default);
    Task DeleteWatchRuleAsync(string ruleId, CancellationToken ct = default);

    Task<IReadOnlyList<DiskAlert>> GetAlertsAsync(bool includeAcknowledged = false, CancellationToken ct = default);
    Task SaveAlertsAsync(IEnumerable<DiskAlert> alerts, CancellationToken ct = default);
    Task AcknowledgeAlertAsync(string alertId, CancellationToken ct = default);

    Task SnoozePathAsync(string path, TimeSpan duration, CancellationToken ct = default);
    Task<bool> IsPathSnoozedAsync(string path, CancellationToken ct = default);

    Task<MonitorSettings> GetSettingsAsync(CancellationToken ct = default);
    Task SaveSettingsAsync(MonitorSettings settings, CancellationToken ct = default);

    Task RecordFreedSpaceAsync(long freedBytes, string description, CancellationToken ct = default);
    Task<long> GetTotalFreedSpaceAsync(CancellationToken ct = default);
}

public interface IWatchRuleEvaluator
{
    Task<IReadOnlyList<DiskAlert>> EvaluateAllRulesAsync(
        IReadOnlyList<DriveOverview> drives,
        CancellationToken ct = default);

    Task<IReadOnlyList<WatchMatchItem>> EvaluateFolderRuleAsync(
        WatchRule rule,
        CancellationToken ct = default);
}

public interface INotificationService
{
    void Initialize();
    void ShowAlertNotification(DiskAlert alert);
    void ShowInfoNotification(string title, string message);
}

public interface IBackgroundMonitorService : IDisposable
{
    event EventHandler<IReadOnlyList<DiskAlert>>? AlertsUpdated;
    event EventHandler<IReadOnlyList<DriveOverview>>? DrivesUpdated;
    bool IsRunning { get; }
    void Start();
    void Stop();
    Task RunCheckNowAsync(CancellationToken ct = default);
}
