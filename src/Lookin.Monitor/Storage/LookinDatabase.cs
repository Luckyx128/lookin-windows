using System.Runtime.InteropServices;
using System.Text.Json;
using Lookin.Core.Models;
using Lookin.Monitor.Contracts;
using Microsoft.Data.Sqlite;

namespace Lookin.Monitor.Storage;

public sealed class LookinDatabase : ILookinDatabase, IDisposable
{
    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private bool _initialized;

    public LookinDatabase(string? dbPath = null)
    {
        if (string.IsNullOrWhiteSpace(dbPath))
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _dbPath = Path.Combine(appData, "Lookin", "lookin.db");
        }
        else
        {
            _dbPath = Path.GetFullPath(dbPath);
        }

        string? dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        };
        _connectionString = builder.ToString();
    }

    public string DatabasePath => _dbPath;

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized)
                return;

            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);

            await using (var pragmaCmd = connection.CreateCommand())
            {
                pragmaCmd.CommandText = @"
                    PRAGMA journal_mode = 'wal';
                    PRAGMA synchronous = NORMAL;
                    PRAGMA foreign_keys = ON;
                ";
                await pragmaCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = @"
                    CREATE TABLE IF NOT EXISTS drive_snapshots (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        drive_letter TEXT NOT NULL,
                        captured_at TEXT NOT NULL,
                        total_bytes INTEGER NOT NULL,
                        used_bytes INTEGER NOT NULL,
                        free_bytes INTEGER NOT NULL,
                        accounted_bytes INTEGER NOT NULL,
                        protected_gap_bytes INTEGER NOT NULL
                    );

                    CREATE INDEX IF NOT EXISTS idx_drive_snapshots_dl_ca 
                        ON drive_snapshots(drive_letter, captured_at DESC);

                    CREATE TABLE IF NOT EXISTS folder_snapshots (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        snapshot_id INTEGER NOT NULL REFERENCES drive_snapshots(id) ON DELETE CASCADE,
                        drive_letter TEXT NOT NULL,
                        folder_path TEXT NOT NULL,
                        name TEXT NOT NULL,
                        size_on_disk INTEGER NOT NULL,
                        logical_size INTEGER NOT NULL,
                        file_count INTEGER NOT NULL,
                        folder_count INTEGER NOT NULL,
                        depth INTEGER NOT NULL,
                        captured_at TEXT NOT NULL
                    );

                    CREATE INDEX IF NOT EXISTS idx_folder_snapshots_sid 
                        ON folder_snapshots(snapshot_id);

                    CREATE INDEX IF NOT EXISTS idx_folder_snapshots_dl_fp 
                        ON folder_snapshots(drive_letter, folder_path);

                    CREATE TABLE IF NOT EXISTS watch_rules (
                        id TEXT PRIMARY KEY,
                        name TEXT NOT NULL,
                        folder_path TEXT NOT NULL,
                        max_age_days INTEGER NOT NULL,
                        min_file_size_bytes INTEGER NOT NULL,
                        extension_filters TEXT NOT NULL,
                        folder_max_total_bytes INTEGER,
                        is_enabled INTEGER NOT NULL,
                        is_built_in INTEGER NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS alerts (
                        id TEXT PRIMARY KEY,
                        alert_type INTEGER NOT NULL,
                        severity INTEGER NOT NULL,
                        title TEXT NOT NULL,
                        message TEXT NOT NULL,
                        target_path TEXT NOT NULL,
                        impact_bytes INTEGER NOT NULL,
                        created_at TEXT NOT NULL,
                        is_acknowledged INTEGER NOT NULL,
                        matched_items_json TEXT NOT NULL
                    );

                    CREATE INDEX IF NOT EXISTS idx_alerts_ack_ca 
                        ON alerts(is_acknowledged, created_at DESC);

                    CREATE TABLE IF NOT EXISTS snoozed_paths (
                        path TEXT PRIMARY KEY,
                        snoozed_until TEXT NOT NULL
                    );

                    CREATE INDEX IF NOT EXISTS idx_snoozed_until 
                        ON snoozed_paths(snoozed_until);

                    CREATE TABLE IF NOT EXISTS settings (
                        key TEXT PRIMARY KEY,
                        value TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS freed_space_log (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        freed_bytes INTEGER NOT NULL,
                        description TEXT NOT NULL,
                        timestamp TEXT NOT NULL
                    );
                ";
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // Seed default built-in watch rules if none exist
            await SeedDefaultRulesIfEmptyAsync(connection, ct).ConfigureAwait(false);

            _initialized = true;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task SeedDefaultRulesIfEmptyAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var checkCmd = connection.CreateCommand();
        checkCmd.CommandText = "SELECT COUNT(*) FROM watch_rules";
        long count = Convert.ToInt64(await checkCmd.ExecuteScalarAsync(ct).ConfigureAwait(false));

        if (count == 0)
        {
            string downloadsPath = GetUserDownloadsPath();

            var rule1 = new WatchRule(
                Id: "builtin_downloads_old",
                Name: "Downloads antigos",
                FolderPath: downloadsPath,
                MaxAgeDays: 30,
                MinFileSizeBytes: 50L * 1024 * 1024,
                ExtensionFilters: Array.Empty<string>(),
                FolderMaxTotalBytes: null,
                IsEnabled: true,
                IsBuiltIn: true);

            var rule2 = new WatchRule(
                Id: "builtin_downloads_installers",
                Name: "Instaladores antigos em Downloads",
                FolderPath: downloadsPath,
                MaxAgeDays: 14,
                MinFileSizeBytes: 20L * 1024 * 1024,
                ExtensionFilters: new[] { ".exe", ".msi", ".msix", ".iso", ".zip", ".rar", ".7z" },
                FolderMaxTotalBytes: null,
                IsEnabled: true,
                IsBuiltIn: true);

            await using var insertCmd = connection.CreateCommand();
            insertCmd.CommandText = @"
                INSERT INTO watch_rules (id, name, folder_path, max_age_days, min_file_size_bytes, extension_filters, folder_max_total_bytes, is_enabled, is_built_in)
                VALUES (@id, @name, @path, @maxAge, @minSize, @exts, @maxTotal, @enabled, @builtIn);
            ";

            void SetParameters(WatchRule rule)
            {
                insertCmd.Parameters.Clear();
                insertCmd.Parameters.AddWithValue("@id", rule.Id);
                insertCmd.Parameters.AddWithValue("@name", rule.Name);
                insertCmd.Parameters.AddWithValue("@path", rule.FolderPath);
                insertCmd.Parameters.AddWithValue("@maxAge", rule.MaxAgeDays);
                insertCmd.Parameters.AddWithValue("@minSize", rule.MinFileSizeBytes);
                insertCmd.Parameters.AddWithValue("@exts", JsonSerializer.Serialize(rule.ExtensionFilters));
                insertCmd.Parameters.AddWithValue("@maxTotal", rule.FolderMaxTotalBytes.HasValue ? rule.FolderMaxTotalBytes.Value : DBNull.Value);
                insertCmd.Parameters.AddWithValue("@enabled", rule.IsEnabled ? 1 : 0);
                insertCmd.Parameters.AddWithValue("@builtIn", rule.IsBuiltIn ? 1 : 0);
            }

            SetParameters(rule1);
            await insertCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            SetParameters(rule2);
            await insertCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    public static string GetUserDownloadsPath()
    {
        try
        {
            // FOLDERID_Downloads: {374DE290-123F-4565-9164-39C4925E467B}
            var downloadsGuid = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            int hr = SHGetKnownFolderPath(downloadsGuid, 0, IntPtr.Zero, out IntPtr ppszPath);
            if (hr == 0 && ppszPath != IntPtr.Zero)
            {
                try
                {
                    string? path = Marshal.PtrToStringUni(ppszPath);
                    if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                        return path;
                }
                finally
                {
                    Marshal.FreeCoTaskMem(ppszPath);
                }
            }
        }
        catch
        {
            // fallback below
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string fallback = Path.Combine(userProfile, "Downloads");
        return Directory.Exists(fallback) ? fallback : userProfile;
    }

    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(
        [MarshalAs(UnmanagedType.LPStruct)] Guid rfid,
        uint dwFlags,
        IntPtr hToken,
        out IntPtr ppszPath);

    public async Task SaveScanSnapshotAsync(ScanResult scanResult, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

            long snapshotId;
            string capturedAtStr = scanResult.ScannedAt.ToString("O");

            await using (var insertDriveCmd = connection.CreateCommand())
            {
                insertDriveCmd.Transaction = transaction;
                insertDriveCmd.CommandText = @"
                    INSERT INTO drive_snapshots (drive_letter, captured_at, total_bytes, used_bytes, free_bytes, accounted_bytes, protected_gap_bytes)
                    VALUES (@dl, @ca, @total, @used, @free, @acc, @gap);
                    SELECT last_insert_rowid();
                ";
                insertDriveCmd.Parameters.AddWithValue("@dl", scanResult.Drive.DriveLetter);
                insertDriveCmd.Parameters.AddWithValue("@ca", capturedAtStr);
                insertDriveCmd.Parameters.AddWithValue("@total", scanResult.Drive.TotalBytes);
                insertDriveCmd.Parameters.AddWithValue("@used", scanResult.Drive.UsedBytes);
                insertDriveCmd.Parameters.AddWithValue("@free", scanResult.Drive.FreeBytes);
                insertDriveCmd.Parameters.AddWithValue("@acc", scanResult.AccountedOnDiskBytes);
                insertDriveCmd.Parameters.AddWithValue("@gap", scanResult.ProtectedGapBytes);

                object? rowIdObj = await insertDriveCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                snapshotId = Convert.ToInt64(rowIdObj);
            }

            // Top 150 folders of depth 1..4 per scan
            var topFolders = scanResult.GetTopFolders(maxCount: 150, minDepth: 1, maxDepth: 4);

            await using (var insertFolderCmd = connection.CreateCommand())
            {
                insertFolderCmd.Transaction = transaction;
                insertFolderCmd.CommandText = @"
                    INSERT INTO folder_snapshots (snapshot_id, drive_letter, folder_path, name, size_on_disk, logical_size, file_count, folder_count, depth, captured_at)
                    VALUES (@sid, @dl, @path, @name, @sod, @log, @fc, @dc, @depth, @ca);
                ";

                var pSid = insertFolderCmd.Parameters.Add("@sid", SqliteType.Integer);
                var pDl = insertFolderCmd.Parameters.Add("@dl", SqliteType.Text);
                var pPath = insertFolderCmd.Parameters.Add("@path", SqliteType.Text);
                var pName = insertFolderCmd.Parameters.Add("@name", SqliteType.Text);
                var pSod = insertFolderCmd.Parameters.Add("@sod", SqliteType.Integer);
                var pLog = insertFolderCmd.Parameters.Add("@log", SqliteType.Integer);
                var pFc = insertFolderCmd.Parameters.Add("@fc", SqliteType.Integer);
                var pDc = insertFolderCmd.Parameters.Add("@dc", SqliteType.Integer);
                var pDepth = insertFolderCmd.Parameters.Add("@depth", SqliteType.Integer);
                var pCa = insertFolderCmd.Parameters.Add("@ca", SqliteType.Text);

                pSid.Value = snapshotId;
                pDl.Value = scanResult.Drive.DriveLetter;
                pCa.Value = capturedAtStr;

                string rootPrefix = scanResult.RootPath.TrimEnd('\\');

                foreach (var folder in topFolders)
                {
                    string rel = folder.FullPath;
                    if (rel.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                        rel = rel[rootPrefix.Length..].Trim('\\');
                    int depth = string.IsNullOrEmpty(rel) ? 0 : rel.Split('\\', StringSplitOptions.RemoveEmptyEntries).Length;

                    pPath.Value = folder.FullPath;
                    pName.Value = folder.Name;
                    pSod.Value = folder.SizeOnDisk;
                    pLog.Value = folder.LogicalSize;
                    pFc.Value = folder.FileCount;
                    pDc.Value = folder.FolderCount;
                    pDepth.Value = depth;

                    await insertFolderCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<IReadOnlyList<DriveSnapshotRecord>> GetDriveHistoryAsync(string driveLetter, int maxEntries = 60, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var records = new List<DriveSnapshotRecord>();

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
            SELECT id, drive_letter, captured_at, total_bytes, used_bytes, free_bytes, accounted_bytes, protected_gap_bytes
            FROM drive_snapshots
            WHERE drive_letter = @dl
            ORDER BY captured_at DESC
            LIMIT @limit;
        ";
        cmd.Parameters.AddWithValue("@dl", driveLetter);
        cmd.Parameters.AddWithValue("@limit", maxEntries);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            records.Add(new DriveSnapshotRecord(
                Id: reader.GetInt64(0),
                DriveLetter: reader.GetString(1),
                CapturedAt: DateTimeOffset.Parse(reader.GetString(2)),
                TotalBytes: reader.GetInt64(3),
                UsedBytes: reader.GetInt64(4),
                FreeBytes: reader.GetInt64(5),
                AccountedBytes: reader.GetInt64(6),
                ProtectedGapBytes: reader.GetInt64(7)));
        }

        return records;
    }

    public async Task<IReadOnlyList<FolderGrowthDelta>> GetRecentGrowthAsync(string driveLetter, int topCount = 25, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var deltas = new List<FolderGrowthDelta>();

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        // Get the 2 most recent snapshot IDs for this drive
        long currSnapshotId = 0, prevSnapshotId = 0;
        DateTimeOffset currTime = DateTimeOffset.MinValue, prevTime = DateTimeOffset.MinValue;

        await using (var getSnapshotsCmd = connection.CreateCommand())
        {
            getSnapshotsCmd.CommandText = @"
                SELECT id, captured_at 
                FROM drive_snapshots 
                WHERE drive_letter = @dl 
                ORDER BY captured_at DESC 
                LIMIT 2;
            ";
            getSnapshotsCmd.Parameters.AddWithValue("@dl", driveLetter);

            await using var reader = await getSnapshotsCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                currSnapshotId = reader.GetInt64(0);
                currTime = DateTimeOffset.Parse(reader.GetString(1));
            }
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                prevSnapshotId = reader.GetInt64(0);
                prevTime = DateTimeOffset.Parse(reader.GetString(1));
            }
        }

        if (currSnapshotId == 0 || prevSnapshotId == 0)
        {
            return deltas; // Not enough snapshots to compare
        }

        await using (var deltaCmd = connection.CreateCommand())
        {
            deltaCmd.CommandText = @"
                SELECT 
                    curr.folder_path,
                    COALESCE(prev.size_on_disk, 0) AS prev_size,
                    curr.size_on_disk AS curr_size,
                    (curr.size_on_disk - COALESCE(prev.size_on_disk, 0)) AS delta
                FROM folder_snapshots curr
                LEFT JOIN folder_snapshots prev 
                    ON curr.folder_path = prev.folder_path AND prev.snapshot_id = @prevId
                WHERE curr.snapshot_id = @currId
                ORDER BY delta DESC
                LIMIT @topCount;
            ";
            deltaCmd.Parameters.AddWithValue("@currId", currSnapshotId);
            deltaCmd.Parameters.AddWithValue("@prevId", prevSnapshotId);
            deltaCmd.Parameters.AddWithValue("@topCount", topCount);

            await using var reader = await deltaCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                string path = reader.GetString(0);
                long prevSize = reader.GetInt64(1);
                long currSize = reader.GetInt64(2);
                long delta = reader.GetInt64(3);

                deltas.Add(new FolderGrowthDelta(
                    FolderPath: path,
                    PreviousBytes: prevSize,
                    CurrentBytes: currSize,
                    DeltaBytes: delta,
                    PreviousCapturedAt: prevTime,
                    CurrentCapturedAt: currTime));
            }
        }

        return deltas;
    }

    public async Task<IReadOnlyList<WatchRule>> GetWatchRulesAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var rules = new List<WatchRule>();

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
            SELECT id, name, folder_path, max_age_days, min_file_size_bytes, extension_filters, folder_max_total_bytes, is_enabled, is_built_in
            FROM watch_rules
            ORDER BY is_built_in DESC, name ASC;
        ";

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            string extsJson = reader.GetString(5);
            string[] exts = Array.Empty<string>();
            if (!string.IsNullOrWhiteSpace(extsJson))
            {
                try
                {
                    exts = JsonSerializer.Deserialize<string[]>(extsJson) ?? Array.Empty<string>();
                }
                catch
                {
                    exts = extsJson.Split(';', StringSplitOptions.RemoveEmptyEntries);
                }
            }

            long? folderMaxTotal = reader.IsDBNull(6) ? null : reader.GetInt64(6);

            rules.Add(new WatchRule(
                Id: reader.GetString(0),
                Name: reader.GetString(1),
                FolderPath: reader.GetString(2),
                MaxAgeDays: reader.GetInt32(3),
                MinFileSizeBytes: reader.GetInt64(4),
                ExtensionFilters: exts,
                FolderMaxTotalBytes: folderMaxTotal,
                IsEnabled: reader.GetInt32(7) != 0,
                IsBuiltIn: reader.GetInt32(8) != 0));
        }

        return rules;
    }

    public async Task UpsertWatchRuleAsync(WatchRule rule, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);

            await using var cmd = connection.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO watch_rules (id, name, folder_path, max_age_days, min_file_size_bytes, extension_filters, folder_max_total_bytes, is_enabled, is_built_in)
                VALUES (@id, @name, @path, @maxAge, @minSize, @exts, @maxTotal, @enabled, @builtIn)
                ON CONFLICT(id) DO UPDATE SET
                    name = excluded.name,
                    folder_path = excluded.folder_path,
                    max_age_days = excluded.max_age_days,
                    min_file_size_bytes = excluded.min_file_size_bytes,
                    extension_filters = excluded.extension_filters,
                    folder_max_total_bytes = excluded.folder_max_total_bytes,
                    is_enabled = excluded.is_enabled,
                    is_built_in = excluded.is_built_in;
            ";

            cmd.Parameters.AddWithValue("@id", rule.Id);
            cmd.Parameters.AddWithValue("@name", rule.Name);
            cmd.Parameters.AddWithValue("@path", rule.FolderPath);
            cmd.Parameters.AddWithValue("@maxAge", rule.MaxAgeDays);
            cmd.Parameters.AddWithValue("@minSize", rule.MinFileSizeBytes);
            cmd.Parameters.AddWithValue("@exts", JsonSerializer.Serialize(rule.ExtensionFilters));
            cmd.Parameters.AddWithValue("@maxTotal", rule.FolderMaxTotalBytes.HasValue ? rule.FolderMaxTotalBytes.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@enabled", rule.IsEnabled ? 1 : 0);
            cmd.Parameters.AddWithValue("@builtIn", rule.IsBuiltIn ? 1 : 0);

            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task DeleteWatchRuleAsync(string ruleId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);

            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM watch_rules WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", ruleId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<IReadOnlyList<DiskAlert>> GetAlertsAsync(bool includeAcknowledged = false, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        var alerts = new List<DiskAlert>();

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = includeAcknowledged
            ? "SELECT id, alert_type, severity, title, message, target_path, impact_bytes, created_at, is_acknowledged, matched_items_json FROM alerts ORDER BY created_at DESC"
            : "SELECT id, alert_type, severity, title, message, target_path, impact_bytes, created_at, is_acknowledged, matched_items_json FROM alerts WHERE is_acknowledged = 0 ORDER BY created_at DESC";

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            string matchedJson = reader.GetString(9);
            IReadOnlyList<WatchMatchItem> matched = Array.Empty<WatchMatchItem>();
            if (!string.IsNullOrWhiteSpace(matchedJson))
            {
                try
                {
                    matched = JsonSerializer.Deserialize<List<WatchMatchItem>>(matchedJson) ?? (IReadOnlyList<WatchMatchItem>)Array.Empty<WatchMatchItem>();
                }
                catch
                {
                    matched = Array.Empty<WatchMatchItem>();
                }
            }

            alerts.Add(new DiskAlert(
                Id: reader.GetString(0),
                Type: (AlertType)reader.GetInt32(1),
                Severity: (AlertSeverity)reader.GetInt32(2),
                Title: reader.GetString(3),
                Message: reader.GetString(4),
                TargetPath: reader.GetString(5),
                ImpactBytes: reader.GetInt64(6),
                CreatedAt: DateTimeOffset.Parse(reader.GetString(7)),
                IsAcknowledged: reader.GetInt32(8) != 0,
                MatchedItems: matched));
        }

        return alerts;
    }

    public async Task SaveAlertsAsync(IEnumerable<DiskAlert> alerts, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                INSERT INTO alerts (id, alert_type, severity, title, message, target_path, impact_bytes, created_at, is_acknowledged, matched_items_json)
                VALUES (@id, @type, @sev, @title, @msg, @path, @impact, @ca, @ack, @items)
                ON CONFLICT(id) DO UPDATE SET
                    alert_type = excluded.alert_type,
                    severity = excluded.severity,
                    title = excluded.title,
                    message = excluded.message,
                    target_path = excluded.target_path,
                    impact_bytes = excluded.impact_bytes,
                    matched_items_json = excluded.matched_items_json;
            ";

            var pId = cmd.Parameters.Add("@id", SqliteType.Text);
            var pType = cmd.Parameters.Add("@type", SqliteType.Integer);
            var pSev = cmd.Parameters.Add("@sev", SqliteType.Integer);
            var pTitle = cmd.Parameters.Add("@title", SqliteType.Text);
            var pMsg = cmd.Parameters.Add("@msg", SqliteType.Text);
            var pPath = cmd.Parameters.Add("@path", SqliteType.Text);
            var pImpact = cmd.Parameters.Add("@impact", SqliteType.Integer);
            var pCa = cmd.Parameters.Add("@ca", SqliteType.Text);
            var pAck = cmd.Parameters.Add("@ack", SqliteType.Integer);
            var pItems = cmd.Parameters.Add("@items", SqliteType.Text);

            foreach (var alert in alerts)
            {
                pId.Value = alert.Id;
                pType.Value = (int)alert.Type;
                pSev.Value = (int)alert.Severity;
                pTitle.Value = alert.Title;
                pMsg.Value = alert.Message;
                pPath.Value = alert.TargetPath;
                pImpact.Value = alert.ImpactBytes;
                pCa.Value = alert.CreatedAt.ToString("O");
                pAck.Value = alert.IsAcknowledged ? 1 : 0;
                pItems.Value = JsonSerializer.Serialize(alert.MatchedItems);

                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task AcknowledgeAlertAsync(string alertId, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);

            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "UPDATE alerts SET is_acknowledged = 1 WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", alertId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task SnoozePathAsync(string path, TimeSpan duration, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string normalized = Path.GetFullPath(path).TrimEnd('\\');
            string untilStr = DateTimeOffset.UtcNow.Add(duration).ToString("O");

            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);

            await using var cmd = connection.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO snoozed_paths (path, snoozed_until)
                VALUES (@path, @until)
                ON CONFLICT(path) DO UPDATE SET snoozed_until = excluded.snoozed_until;
            ";
            cmd.Parameters.AddWithValue("@path", normalized);
            cmd.Parameters.AddWithValue("@until", untilStr);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<bool> IsPathSnoozedAsync(string path, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        string normalized = Path.GetFullPath(path).TrimEnd('\\');
        string nowStr = DateTimeOffset.UtcNow.ToString("O");

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        // First clean up expired entries
        await using (var cleanupCmd = connection.CreateCommand())
        {
            cleanupCmd.CommandText = "DELETE FROM snoozed_paths WHERE snoozed_until <= @now";
            cleanupCmd.Parameters.AddWithValue("@now", nowStr);
            await cleanupCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // Check if exact path or parent path is snoozed
        await using (var checkCmd = connection.CreateCommand())
        {
            checkCmd.CommandText = @"
                SELECT 1 FROM snoozed_paths 
                WHERE snoozed_until > @now 
                  AND (@target = path OR @target LIKE path || '\%')
                LIMIT 1;
            ";
            checkCmd.Parameters.AddWithValue("@now", nowStr);
            checkCmd.Parameters.AddWithValue("@target", normalized);

            object? result = await checkCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return result != null;
        }
    }

    public async Task<MonitorSettings> GetSettingsAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE key = 'monitor_settings' LIMIT 1";

        object? val = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (val is string json && !string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var settings = JsonSerializer.Deserialize<MonitorSettings>(json);
                if (settings != null)
                    return settings;
            }
            catch
            {
                // Fall back to defaults
            }
        }

        return new MonitorSettings();
    }

    public async Task SaveSettingsAsync(MonitorSettings settings, CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });

            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);

            await using var cmd = connection.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO settings (key, value)
                VALUES ('monitor_settings', @val)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            ";
            cmd.Parameters.AddWithValue("@val", json);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task RecordFreedSpaceAsync(long freedBytes, string description, CancellationToken ct = default)
    {
        if (freedBytes <= 0)
            return;

        await InitializeAsync(ct).ConfigureAwait(false);
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);

            await using var cmd = connection.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO freed_space_log (freed_bytes, description, timestamp)
                VALUES (@bytes, @desc, @ts);
            ";
            cmd.Parameters.AddWithValue("@bytes", freedBytes);
            cmd.Parameters.AddWithValue("@desc", description ?? string.Empty);
            cmd.Parameters.AddWithValue("@ts", DateTimeOffset.UtcNow.ToString("O"));

            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<long> GetTotalFreedSpaceAsync(CancellationToken ct = default)
    {
        await InitializeAsync(ct).ConfigureAwait(false);

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(SUM(freed_bytes), 0) FROM freed_space_log";

        object? result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt64(result);
    }

    public void Dispose()
    {
        _lock.Dispose();
    }
}
