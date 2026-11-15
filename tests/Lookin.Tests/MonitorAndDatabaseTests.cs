using Lookin.Core.Models;
using Lookin.Monitor.Contracts;
using Lookin.Monitor.Rules;
using Lookin.Monitor.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Lookin.Tests;

public class MonitorAndDatabaseTests
{
    #region 1. LookinDatabase Tests

    [Fact]
    public async Task LookinDatabase_Initialize_CreatesWalModeAndBuiltInRules()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"lookin_test_init_{Guid.NewGuid():N}.db");
        using var db = new LookinDatabase(dbPath);

        try
        {
            await db.InitializeAsync();

            // Verify SQLite PRAGMA journal_mode is WAL
            using var conn = new SqliteConnection($"Data Source={dbPath}");
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode;";
            string? journalMode = (string?)await cmd.ExecuteScalarAsync();
            Assert.Equal("wal", journalMode?.ToLowerInvariant());

            // Verify built-in watch rules seeded
            var rules = await db.GetWatchRulesAsync();
            Assert.NotEmpty(rules);

            var oldDownloads = rules.FirstOrDefault(r => r.Id == "builtin_downloads_old");
            Assert.NotNull(oldDownloads);
            Assert.True(oldDownloads.IsBuiltIn);
            Assert.True(oldDownloads.IsEnabled);
            Assert.Equal(30, oldDownloads.MaxAgeDays);

            var installers = rules.FirstOrDefault(r => r.Id == "builtin_downloads_installers");
            Assert.NotNull(installers);
            Assert.True(installers.IsBuiltIn);
            Assert.True(installers.IsEnabled);
            Assert.Contains(".exe", installers.ExtensionFilters);
        }
        finally
        {
            db.Dispose();
            SqliteConnection.ClearAllPools();
            TryDeleteFile(dbPath);
            TryDeleteFile(dbPath + "-wal");
            TryDeleteFile(dbPath + "-shm");
        }
    }

    [Fact]
    public async Task LookinDatabase_SaveScanSnapshotAndGetRecentGrowth_CalculatesDeltaBytesCorrectly()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"lookin_test_growth_{Guid.NewGuid():N}.db");
        using var db = new LookinDatabase(dbPath);

        try
        {
            await db.InitializeAsync();

            var drive = new DriveOverview(
                DriveLetter: "C:",
                RootPath: @"C:\",
                VolumeLabel: "System",
                FileSystem: "NTFS",
                DriveType: DriveType.Fixed,
                TotalBytes: 500L * 1024 * 1024 * 1024,
                FreeBytes: 300L * 1024 * 1024 * 1024,
                UsedBytes: 200L * 1024 * 1024 * 1024,
                IsNtfs: true,
                IsReady: true);

            // Scan 1: Projects (10 GB) and Downloads (5 GB)
            var scan1Nodes = new ScanNode[3];
            scan1Nodes[0] = new ScanNode
            {
                Name = @"C:\",
                ParentIndex = -1,
                FirstChildIndex = 1,
                NextSiblingIndex = -1,
                Flags = ScanNodeFlags.IsDirectory,
                SizeOnDisk = 15L * 1024 * 1024 * 1024,
                LogicalSize = 15L * 1024 * 1024 * 1024,
                FileCount = 100,
                FolderCount = 2
            };
            scan1Nodes[1] = new ScanNode
            {
                Name = "Projects",
                ParentIndex = 0,
                FirstChildIndex = -1,
                NextSiblingIndex = 2,
                Flags = ScanNodeFlags.IsDirectory,
                SizeOnDisk = 10L * 1024 * 1024 * 1024, // 10 GB
                LogicalSize = 10L * 1024 * 1024 * 1024,
                FileCount = 60,
                FolderCount = 0
            };
            scan1Nodes[2] = new ScanNode
            {
                Name = "Downloads",
                ParentIndex = 0,
                FirstChildIndex = -1,
                NextSiblingIndex = -1,
                Flags = ScanNodeFlags.IsDirectory,
                SizeOnDisk = 5L * 1024 * 1024 * 1024, // 5 GB
                LogicalSize = 5L * 1024 * 1024 * 1024,
                FileCount = 40,
                FolderCount = 0
            };

            var scan1 = new ScanResult
            {
                RootPath = @"C:\",
                Drive = drive,
                ModeUsed = ScanMode.Win32Fast,
                ScannedAt = DateTimeOffset.UtcNow.AddHours(-2),
                Duration = TimeSpan.FromSeconds(5),
                AccountedOnDiskBytes = 15L * 1024 * 1024 * 1024,
                AccountedLogicalBytes = 15L * 1024 * 1024 * 1024,
                CloudPlaceholderBytes = 0,
                HardlinkSavedBytes = 0,
                ProtectedGapBytes = 0,
                Nodes = scan1Nodes
            };

            await db.SaveScanSnapshotAsync(scan1);

            // Scan 2: Projects grew by 8 GB (to 18 GB), Downloads grew by 1 GB (to 6 GB)
            var scan2Nodes = new ScanNode[3];
            scan2Nodes[0] = new ScanNode
            {
                Name = @"C:\",
                ParentIndex = -1,
                FirstChildIndex = 1,
                NextSiblingIndex = -1,
                Flags = ScanNodeFlags.IsDirectory,
                SizeOnDisk = 24L * 1024 * 1024 * 1024,
                LogicalSize = 24L * 1024 * 1024 * 1024,
                FileCount = 130,
                FolderCount = 2
            };
            scan2Nodes[1] = new ScanNode
            {
                Name = "Projects",
                ParentIndex = 0,
                FirstChildIndex = -1,
                NextSiblingIndex = 2,
                Flags = ScanNodeFlags.IsDirectory,
                SizeOnDisk = 18L * 1024 * 1024 * 1024, // 18 GB (+8 GB)
                LogicalSize = 18L * 1024 * 1024 * 1024,
                FileCount = 80,
                FolderCount = 0
            };
            scan2Nodes[2] = new ScanNode
            {
                Name = "Downloads",
                ParentIndex = 0,
                FirstChildIndex = -1,
                NextSiblingIndex = -1,
                Flags = ScanNodeFlags.IsDirectory,
                SizeOnDisk = 6L * 1024 * 1024 * 1024, // 6 GB (+1 GB)
                LogicalSize = 6L * 1024 * 1024 * 1024,
                FileCount = 50,
                FolderCount = 0
            };

            var scan2 = new ScanResult
            {
                RootPath = @"C:\",
                Drive = drive with { UsedBytes = 209L * 1024 * 1024 * 1024 },
                ModeUsed = ScanMode.Win32Fast,
                ScannedAt = DateTimeOffset.UtcNow,
                Duration = TimeSpan.FromSeconds(6),
                AccountedOnDiskBytes = 24L * 1024 * 1024 * 1024,
                AccountedLogicalBytes = 24L * 1024 * 1024 * 1024,
                CloudPlaceholderBytes = 0,
                HardlinkSavedBytes = 0,
                ProtectedGapBytes = 0,
                Nodes = scan2Nodes
            };

            await db.SaveScanSnapshotAsync(scan2);

            var deltas = await db.GetRecentGrowthAsync("C:", topCount: 10);

            Assert.NotNull(deltas);
            Assert.True(deltas.Count >= 2);

            var projectsDelta = deltas.FirstOrDefault(d => d.FolderPath.EndsWith("Projects", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(projectsDelta);
            Assert.Equal(10L * 1024 * 1024 * 1024, projectsDelta.PreviousBytes);
            Assert.Equal(18L * 1024 * 1024 * 1024, projectsDelta.CurrentBytes);
            Assert.Equal(8L * 1024 * 1024 * 1024, projectsDelta.DeltaBytes);

            var downloadsDelta = deltas.FirstOrDefault(d => d.FolderPath.EndsWith("Downloads", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(downloadsDelta);
            Assert.Equal(5L * 1024 * 1024 * 1024, downloadsDelta.PreviousBytes);
            Assert.Equal(6L * 1024 * 1024 * 1024, downloadsDelta.CurrentBytes);
            Assert.Equal(1L * 1024 * 1024 * 1024, downloadsDelta.DeltaBytes);
        }
        finally
        {
            db.Dispose();
            SqliteConnection.ClearAllPools();
            TryDeleteFile(dbPath);
            TryDeleteFile(dbPath + "-wal");
            TryDeleteFile(dbPath + "-shm");
        }
    }

    [Fact]
    public async Task LookinDatabase_SaveAlertsAndAcknowledge_PersistsAndFiltersCorrectly()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"lookin_test_alerts_{Guid.NewGuid():N}.db");
        using var db = new LookinDatabase(dbPath);

        try
        {
            await db.InitializeAsync();

            var alert1 = new DiskAlert(
                Id: "alert_test_1",
                Type: AlertType.LowDiskSpace,
                Severity: AlertSeverity.Critical,
                Title: "Espaço Crítico em C:",
                Message: "Menos de 5% livres",
                TargetPath: @"C:\",
                ImpactBytes: 100L * 1024 * 1024 * 1024,
                CreatedAt: DateTimeOffset.UtcNow,
                IsAcknowledged: false,
                MatchedItems: Array.Empty<WatchMatchItem>());

            var alert2 = new DiskAlert(
                Id: "alert_test_2",
                Type: AlertType.OldFilesInWatchedFolder,
                Severity: AlertSeverity.Warning,
                Title: "Arquivos Antigos em Downloads",
                Message: "5 arquivos antigos ocupando 10 GB",
                TargetPath: @"C:\Users\Lucas\Downloads",
                ImpactBytes: 10L * 1024 * 1024 * 1024,
                CreatedAt: DateTimeOffset.UtcNow,
                IsAcknowledged: false,
                MatchedItems: new[]
                {
                    new WatchMatchItem(
                        FullPath: @"C:\Users\Lucas\Downloads\installer.iso",
                        Name: "installer.iso",
                        SizeBytes: 5L * 1024 * 1024 * 1024,
                        LastModifiedAt: DateTimeOffset.UtcNow.AddDays(-40),
                        CreatedAt: DateTimeOffset.UtcNow.AddDays(-40),
                        AgeDays: 40)
                });

            await db.SaveAlertsAsync(new[] { alert1, alert2 });

            var unacknowledged = await db.GetAlertsAsync(includeAcknowledged: false);
            Assert.Equal(2, unacknowledged.Count);

            // Acknowledge alert 1
            await db.AcknowledgeAlertAsync("alert_test_1");

            var pendingAfterAck = await db.GetAlertsAsync(includeAcknowledged: false);
            Assert.Single(pendingAfterAck);
            Assert.Equal("alert_test_2", pendingAfterAck[0].Id);

            var allAlerts = await db.GetAlertsAsync(includeAcknowledged: true);
            Assert.Equal(2, allAlerts.Count);
            var acked = allAlerts.First(a => a.Id == "alert_test_1");
            Assert.True(acked.IsAcknowledged);
        }
        finally
        {
            db.Dispose();
            SqliteConnection.ClearAllPools();
            TryDeleteFile(dbPath);
            TryDeleteFile(dbPath + "-wal");
            TryDeleteFile(dbPath + "-shm");
        }
    }

    [Fact]
    public async Task LookinDatabase_SnoozePath_HandlesExpirationAndSubpaths()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"lookin_test_snooze_{Guid.NewGuid():N}.db");
        using var db = new LookinDatabase(dbPath);

        try
        {
            await db.InitializeAsync();

            string parentFolder = @"C:\WatchedFolder";
            await db.SnoozePathAsync(parentFolder, TimeSpan.FromHours(2));

            // Exact path matches
            Assert.True(await db.IsPathSnoozedAsync(@"C:\WatchedFolder"));

            // Subpaths match
            Assert.True(await db.IsPathSnoozedAsync(@"C:\WatchedFolder\Sub\file.txt"));
            Assert.True(await db.IsPathSnoozedAsync(@"C:\WatchedFolder\NestedFolder"));

            // Unrelated paths do not match
            Assert.False(await db.IsPathSnoozedAsync(@"C:\OtherFolder"));
            Assert.False(await db.IsPathSnoozedAsync(@"C:\WatchedFolderOther"));

            // Expired snooze check
            string expiredFolder = @"C:\ExpiredFolder";
            await db.SnoozePathAsync(expiredFolder, TimeSpan.FromSeconds(-5)); // Expired in past

            Assert.False(await db.IsPathSnoozedAsync(expiredFolder));
        }
        finally
        {
            db.Dispose();
            SqliteConnection.ClearAllPools();
            TryDeleteFile(dbPath);
            TryDeleteFile(dbPath + "-wal");
            TryDeleteFile(dbPath + "-shm");
        }
    }

    [Fact]
    public async Task LookinDatabase_RecordAndGetTotalFreedSpace_CalculatesCumulativeSum()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"lookin_test_freed_{Guid.NewGuid():N}.db");
        using var db = new LookinDatabase(dbPath);

        try
        {
            await db.InitializeAsync();

            Assert.Equal(0, await db.GetTotalFreedSpaceAsync());

            await db.RecordFreedSpaceAsync(1024, "Limpeza 1");
            await db.RecordFreedSpaceAsync(4096, "Limpeza 2");
            await db.RecordFreedSpaceAsync(-100, "Ignored negative"); // Should be ignored

            long total = await db.GetTotalFreedSpaceAsync();
            Assert.Equal(5120, total);
        }
        finally
        {
            db.Dispose();
            SqliteConnection.ClearAllPools();
            TryDeleteFile(dbPath);
            TryDeleteFile(dbPath + "-wal");
            TryDeleteFile(dbPath + "-shm");
        }
    }

    #endregion

    #region 2. WatchRuleEvaluator Tests

    [Fact]
    public async Task WatchRuleEvaluator_MatchingRules_FiltersByAgeSizeAndSnooze()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"lookin_test_rule_eval_{Guid.NewGuid():N}.db");
        string watchDir = Path.Combine(Path.GetTempPath(), $"Lookin_Watch_Dir_{Guid.NewGuid():N}");

        using var db = new LookinDatabase(dbPath);
        await db.InitializeAsync();

        Directory.CreateDirectory(watchDir);

        try
        {
            // 1. Old large file (> 30 days old, > 50 MB) -> Should MATCH!
            string oldLargeFile = Path.Combine(watchDir, "old_large.iso");
            CreateSparseOrDenseFile(oldLargeFile, 60L * 1024 * 1024); // 60 MB
            SetFileAge(oldLargeFile, daysOld: 45);

            // 2. New large file (2 days old, > 50 MB) -> Should NOT match (too new)
            string newLargeFile = Path.Combine(watchDir, "new_large.iso");
            CreateSparseOrDenseFile(newLargeFile, 60L * 1024 * 1024);
            SetFileAge(newLargeFile, daysOld: 2);

            // 3. Old small file (> 30 days old, 10 MB) -> Should NOT match (too small)
            string oldSmallFile = Path.Combine(watchDir, "old_small.iso");
            CreateSparseOrDenseFile(oldSmallFile, 10L * 1024 * 1024);
            SetFileAge(oldSmallFile, daysOld: 45);

            // 4. Old large file (> 30 days old, > 50 MB) but SNOOZED -> Should NOT match (snoozed)
            string snoozedOldLargeFile = Path.Combine(watchDir, "snoozed_old_large.iso");
            CreateSparseOrDenseFile(snoozedOldLargeFile, 60L * 1024 * 1024);
            SetFileAge(snoozedOldLargeFile, daysOld: 45);
            await db.SnoozePathAsync(snoozedOldLargeFile, TimeSpan.FromDays(30));

            // 5. Old large file with different extension (.txt) -> Should NOT match (filtered by .iso)
            string oldLargeTxt = Path.Combine(watchDir, "old_large.txt");
            CreateSparseOrDenseFile(oldLargeTxt, 60L * 1024 * 1024);
            SetFileAge(oldLargeTxt, daysOld: 45);

            var rule = new WatchRule(
                Id: "rule_test_custom",
                Name: "Arquivos Grandes Antigos",
                FolderPath: watchDir,
                MaxAgeDays: 30,
                MinFileSizeBytes: 50L * 1024 * 1024,
                ExtensionFilters: new[] { ".iso" },
                FolderMaxTotalBytes: null,
                IsEnabled: true,
                IsBuiltIn: false);

            var evaluator = new WatchRuleEvaluator(db);
            var matches = await evaluator.EvaluateFolderRuleAsync(rule);

            Assert.Single(matches);
            Assert.Equal(Path.GetFullPath(oldLargeFile), Path.GetFullPath(matches[0].FullPath));
            Assert.Equal("old_large.iso", matches[0].Name);
            Assert.Equal(60L * 1024 * 1024, matches[0].SizeBytes);
            Assert.True(matches[0].AgeDays >= 40);
        }
        finally
        {
            db.Dispose();
            SqliteConnection.ClearAllPools();
            TryDeleteFile(dbPath);
            TryDeleteFile(dbPath + "-wal");
            TryDeleteFile(dbPath + "-shm");

            if (Directory.Exists(watchDir))
            {
                try
                {
                    Directory.Delete(watchDir, recursive: true);
                }
                catch { }
            }
        }
    }

    private static void CreateSparseOrDenseFile(string filePath, long sizeBytes)
    {
        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        fs.SetLength(sizeBytes);
        // Write 1 byte at the end to guarantee file size allocation
        fs.Position = sizeBytes - 1;
        fs.WriteByte(0x7F);
    }

    private static void SetFileAge(string filePath, int daysOld)
    {
        var past = DateTime.UtcNow.AddDays(-daysOld);
        File.SetCreationTimeUtc(filePath, past);
        File.SetLastWriteTimeUtc(filePath, past);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    #endregion
}
