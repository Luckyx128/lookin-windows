using System.Collections.Concurrent;
using Lookin.Core.Interfaces;
using Lookin.Core.Models;
using Lookin.Monitor.Contracts;

namespace Lookin.Monitor.Services;

public sealed class BackgroundMonitorService : IBackgroundMonitorService
{
    private readonly IVolumeDiscoveryService _volumeDiscoveryService;
    private readonly ILookinDatabase _db;
    private readonly IWatchRuleEvaluator _ruleEvaluator;
    private readonly INotificationService _notificationService;
    private readonly IDiskScanner? _diskScanner;

    private readonly SemaphoreSlim _checkLock = new(1, 1);
    private readonly SemaphoreSlim _autoScanLock = new(1, 1);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _notificationCooldowns = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _folderDebounceTokens = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _cts;
    private bool _disposed;

    public event EventHandler<IReadOnlyList<DiskAlert>>? AlertsUpdated;
    public event EventHandler<IReadOnlyList<DriveOverview>>? DrivesUpdated;

    public bool IsRunning { get; private set; }

    public BackgroundMonitorService(
        IVolumeDiscoveryService volumeDiscoveryService,
        ILookinDatabase db,
        IWatchRuleEvaluator ruleEvaluator,
        INotificationService notificationService,
        IDiskScanner? diskScanner = null)
    {
        _volumeDiscoveryService = volumeDiscoveryService ?? throw new ArgumentNullException(nameof(volumeDiscoveryService));
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _ruleEvaluator = ruleEvaluator ?? throw new ArgumentNullException(nameof(ruleEvaluator));
        _notificationService = notificationService ?? throw new ArgumentNullException(nameof(notificationService));
        _diskScanner = diskScanner;
    }

    public void Start()
    {
        if (IsRunning || _disposed)
            return;

        IsRunning = true;
        _cts = new CancellationTokenSource();

        _notificationService.Initialize();

        // Start background periodic check loop
        _ = Task.Run(() => BackgroundLoopAsync(_cts.Token));

        // Start file system watchers for active watch rules
        _ = Task.Run(() => SetupWatchersAsync(_cts.Token));

        // Start independent background auto scan loop (with initial 2 min delay)
        if (_diskScanner != null)
        {
            _ = Task.Run(() => AutoScanLoopAsync(_cts.Token));
        }

        // Trigger immediate quick check (drives + alerts)
        _ = Task.Run(() => RunCheckNowAsync(_cts.Token));
    }

    public void Stop()
    {
        if (!IsRunning)
            return;

        IsRunning = false;

        try
        {
            _cts?.Cancel();
        }
        catch
        {
            // Ignore cancellation disposal exceptions
        }

        ClearWatchers();
    }

    public async Task RunCheckNowAsync(CancellationToken ct = default)
    {
        // Don't queue overlapping runs
        if (!await _checkLock.WaitAsync(0, ct).ConfigureAwait(false))
            return;

        try
        {
            // 1. Discover active volumes
            var drives = await _volumeDiscoveryService.GetDrivesAsync(ct).ConfigureAwait(false);
            DrivesUpdated?.Invoke(this, drives);

            // 2. Evaluate watch and disk rules
            var alerts = await _ruleEvaluator.EvaluateAllRulesAsync(drives, ct).ConfigureAwait(false);

            // 3. Persist alerts
            await _db.SaveAlertsAsync(alerts, ct).ConfigureAwait(false);
            AlertsUpdated?.Invoke(this, alerts);

            // 4. Send toast notifications respecting cooldown
            var settings = await _db.GetSettingsAsync(ct).ConfigureAwait(false);
            if (settings.EnableToastNotifications)
            {
                var now = DateTimeOffset.UtcNow;
                foreach (var alert in alerts)
                {
                    if (alert.IsAcknowledged)
                        continue;

                    string cooldownKey = $"{alert.Type}_{alert.TargetPath}";
                    if (!_notificationCooldowns.TryGetValue(cooldownKey, out var lastNotified) ||
                        (now - lastNotified) > TimeSpan.FromMinutes(60))
                    {
                        _notificationCooldowns[cooldownKey] = now;
                        _notificationService.ShowAlertNotification(alert);
                    }
                }
            }
        }
        finally
        {
            _checkLock.Release();
        }
    }

    private async Task BackgroundLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var settings = await _db.GetSettingsAsync(ct).ConfigureAwait(false);
                int intervalMinutes = Math.Max(1, settings.DiskCheckIntervalMinutes);

                await Task.Delay(TimeSpan.FromMinutes(intervalMinutes), ct).ConfigureAwait(false);

                if (!ct.IsCancellationRequested)
                {
                    await RunCheckNowAsync(ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Continue loop after delay on error
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task AutoScanLoopAsync(CancellationToken ct)
    {
        // Initial delay (~2 minutes) to prevent aggressive scanning on cold start
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_diskScanner != null && await _autoScanLock.WaitAsync(0, ct).ConfigureAwait(false))
                {
                    try
                    {
                        var settings = await _db.GetSettingsAsync(ct).ConfigureAwait(false);
                        if (settings.AutoFullScanIntervalHours > 0)
                        {
                            var drives = await _volumeDiscoveryService.GetDrivesAsync(ct).ConfigureAwait(false);
                            foreach (var drive in drives)
                            {
                                ct.ThrowIfCancellationRequested();
                                if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                                    continue;

                                var history = await _db.GetDriveHistoryAsync(drive.DriveLetter, maxEntries: 1, ct).ConfigureAwait(false);
                                bool needsScan = history.Count == 0 ||
                                    (DateTimeOffset.UtcNow - history[0].CapturedAt) >= TimeSpan.FromHours(settings.AutoFullScanIntervalHours);

                                if (needsScan)
                                {
                                    try
                                    {
                                        var scanResult = await _diskScanner.ScanAsync(drive.RootPath, ScanMode.Auto, null, ct).ConfigureAwait(false);
                                        await _db.SaveScanSnapshotAsync(scanResult, ct).ConfigureAwait(false);
                                    }
                                    catch
                                    {
                                        // Background scan failure should not disrupt the monitor service
                                    }
                                }
                            }
                        }
                    }
                    finally
                    {
                        _autoScanLock.Release();
                    }
                }

                // Check again every 15 minutes
                await Task.Delay(TimeSpan.FromMinutes(15), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(1), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task SetupWatchersAsync(CancellationToken ct)
    {
        try
        {
            var rules = await _db.GetWatchRulesAsync(ct).ConfigureAwait(false);
            ClearWatchers();

            foreach (var rule in rules)
            {
                if (!rule.IsEnabled || string.IsNullOrWhiteSpace(rule.FolderPath) || !Directory.Exists(rule.FolderPath))
                    continue;

                try
                {
                    var watcher = new FileSystemWatcher(rule.FolderPath)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.DirectoryName,
                        EnableRaisingEvents = true
                    };

                    FileSystemEventHandler onChange = (_, _) => DebounceFolderCheck(rule);
                    RenamedEventHandler onRename = (_, _) => DebounceFolderCheck(rule);

                    watcher.Created += onChange;
                    watcher.Changed += onChange;
                    watcher.Deleted += onChange;
                    watcher.Renamed += onRename;

                    lock (_watchers)
                    {
                        _watchers.Add(watcher);
                    }
                }
                catch
                {
                    // Ignore inaccessible or unsupported directory watchers
                }
            }
        }
        catch
        {
            // Ignore error loading rules
        }
    }

    private void DebounceFolderCheck(WatchRule rule)
    {
        if (!IsRunning || _disposed)
            return;

        // Cancel previous pending check for this rule
        if (_folderDebounceTokens.TryGetValue(rule.Id, out var oldCts))
        {
            try { oldCts.Cancel(); } catch { }
            try { oldCts.Dispose(); } catch { }
        }

        var newCts = new CancellationTokenSource();
        _folderDebounceTokens[rule.Id] = newCts;

        _ = Task.Run(async () =>
        {
            try
            {
                // Debounce window (3 seconds)
                await Task.Delay(TimeSpan.FromSeconds(3), newCts.Token).ConfigureAwait(false);

                if (!newCts.Token.IsCancellationRequested)
                {
                    var matches = await _ruleEvaluator.EvaluateFolderRuleAsync(rule, newCts.Token).ConfigureAwait(false);
                    if (matches.Count > 0)
                    {
                        long totalBytes = matches.Sum(m => m.SizeBytes);
                        var alert = new DiskAlert(
                            Id: $"rule_{rule.Id}_{DateTimeOffset.UtcNow:yyyyMMdd}",
                            Type: AlertType.OldFilesInWatchedFolder,
                            Severity: totalBytes >= 5L * 1024 * 1024 * 1024 ? AlertSeverity.Warning : AlertSeverity.Info,
                            Title: $"Arquivos antigos em {rule.Name}",
                            Message: $"Encontrados {matches.Count} arquivos em \"{rule.FolderPath}\" ocupando {ByteFormatter.Format(totalBytes)}.",
                            TargetPath: rule.FolderPath,
                            ImpactBytes: totalBytes,
                            CreatedAt: DateTimeOffset.UtcNow,
                            IsAcknowledged: false,
                            MatchedItems: matches);

                        await _db.SaveAlertsAsync(new[] { alert }, newCts.Token).ConfigureAwait(false);
                        var allAlerts = await _db.GetAlertsAsync(false, newCts.Token).ConfigureAwait(false);
                        AlertsUpdated?.Invoke(this, allAlerts);

                        // Toast with cooldown
                        string cooldownKey = $"{alert.Type}_{alert.TargetPath}";
                        var now = DateTimeOffset.UtcNow;
                        if (!_notificationCooldowns.TryGetValue(cooldownKey, out var lastNotified) ||
                            (now - lastNotified) > TimeSpan.FromMinutes(60))
                        {
                            _notificationCooldowns[cooldownKey] = now;
                            _notificationService.ShowAlertNotification(alert);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Debounce cancelled by newer event
            }
            catch
            {
                // Ignore unexpected errors in debounced evaluation
            }
        });
    }

    private void ClearWatchers()
    {
        lock (_watchers)
        {
            foreach (var watcher in _watchers)
            {
                try
                {
                    watcher.EnableRaisingEvents = false;
                    watcher.Dispose();
                }
                catch
                {
                    // Ignore
                }
            }
            _watchers.Clear();
        }

        foreach (var kvp in _folderDebounceTokens)
        {
            try { kvp.Value.Cancel(); } catch { }
            try { kvp.Value.Dispose(); } catch { }
        }
        _folderDebounceTokens.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Stop();
        _cts?.Dispose();
        _checkLock.Dispose();
        _autoScanLock.Dispose();
    }
}
