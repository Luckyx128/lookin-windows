using System.Runtime.InteropServices;
using Lookin.Core.Models;
using Lookin.Monitor.Contracts;

namespace Lookin.Monitor.Rules;

public sealed class WatchRuleEvaluator : IWatchRuleEvaluator
{
    private readonly ILookinDatabase _db;

    public WatchRuleEvaluator(ILookinDatabase db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public async Task<IReadOnlyList<DiskAlert>> EvaluateAllRulesAsync(
        IReadOnlyList<DriveOverview> drives,
        CancellationToken ct = default)
    {
        var alerts = new List<DiskAlert>();
        var settings = await _db.GetSettingsAsync(ct).ConfigureAwait(false);
        var thresholds = settings.Thresholds;

        // 1. Check drive thresholds (Low Disk Space)
        foreach (var drive in drives)
        {
            ct.ThrowIfCancellationRequested();
            if (!drive.IsReady || drive.TotalBytes <= 0)
                continue;

            if (await _db.IsPathSnoozedAsync(drive.RootPath, ct).ConfigureAwait(false))
                continue;

            double freePct = drive.FreePercentage;
            long freeBytes = drive.FreeBytes;

            if (freePct <= thresholds.CriticalFreePercent || freeBytes <= thresholds.CriticalFreeBytes)
            {
                alerts.Add(new DiskAlert(
                    Id: $"disk_critical_{drive.DriveLetter}_{DateTimeOffset.UtcNow:yyyyMMdd}",
                    Type: AlertType.LowDiskSpace,
                    Severity: AlertSeverity.Critical,
                    Title: $"Espaço Crítico no disco ({drive.DriveLetter})",
                    Message: $"O disco {drive.DriveLetter} possui apenas {ByteFormatter.Format(freeBytes)} livres ({freePct:F1}%). Libere espaço imediatamente para evitar instabilidade no sistema.",
                    TargetPath: drive.RootPath,
                    ImpactBytes: drive.UsedBytes,
                    CreatedAt: DateTimeOffset.UtcNow,
                    IsAcknowledged: false,
                    MatchedItems: Array.Empty<WatchMatchItem>()));
            }
            else if (freePct <= thresholds.WarningFreePercent || freeBytes <= thresholds.WarningFreeBytes)
            {
                alerts.Add(new DiskAlert(
                    Id: $"disk_warning_{drive.DriveLetter}_{DateTimeOffset.UtcNow:yyyyMMdd}",
                    Type: AlertType.LowDiskSpace,
                    Severity: AlertSeverity.Warning,
                    Title: $"Pouco espaço no disco ({drive.DriveLetter})",
                    Message: $"O disco {drive.DriveLetter} possui {ByteFormatter.Format(freeBytes)} livres ({freePct:F1}%).",
                    TargetPath: drive.RootPath,
                    ImpactBytes: drive.UsedBytes,
                    CreatedAt: DateTimeOffset.UtcNow,
                    IsAcknowledged: false,
                    MatchedItems: Array.Empty<WatchMatchItem>()));
            }

            // 2. Rapid Growth detection
            var history = await _db.GetDriveHistoryAsync(drive.DriveLetter, maxEntries: 2, ct).ConfigureAwait(false);
            if (history.Count >= 2)
            {
                long usedGrowth = history[0].UsedBytes - history[1].UsedBytes;
                if (usedGrowth >= thresholds.RapidGrowthThresholdBytes)
                {
                    var culpritFolders = await _db.GetRecentGrowthAsync(drive.DriveLetter, topCount: 5, ct).ConfigureAwait(false);
                    var growing = culpritFolders.Where(c => c.DeltaBytes > 0).ToList();

                    string details = growing.Count > 0
                        ? " Pastas com maior crescimento: " + string.Join(", ", growing.Take(3).Select(c => $"{Path.GetFileName(c.FolderPath.TrimEnd('\\'))} (+{ByteFormatter.Format(c.DeltaBytes)})")) + "."
                        : string.Empty;

                    alerts.Add(new DiskAlert(
                        Id: $"rapid_growth_{drive.DriveLetter}_{history[0].CapturedAt:yyyyMMddHH}",
                        Type: AlertType.RapidGrowth,
                        Severity: AlertSeverity.Warning,
                        Title: $"Crescimento Rápido Detectado ({drive.DriveLetter})",
                        Message: $"O consumo do disco {drive.DriveLetter} aumentou em {ByteFormatter.Format(usedGrowth)} recentemente.{details}",
                        TargetPath: drive.RootPath,
                        ImpactBytes: usedGrowth,
                        CreatedAt: DateTimeOffset.UtcNow,
                        IsAcknowledged: false,
                        MatchedItems: Array.Empty<WatchMatchItem>()));
                }
            }
        }

        // 3. Evaluate Watched Folders Rules
        var watchRules = await _db.GetWatchRulesAsync(ct).ConfigureAwait(false);
        foreach (var rule in watchRules)
        {
            ct.ThrowIfCancellationRequested();
            if (!rule.IsEnabled)
                continue;

            if (await _db.IsPathSnoozedAsync(rule.FolderPath, ct).ConfigureAwait(false))
                continue;

            var matches = await EvaluateFolderRuleAsync(rule, ct).ConfigureAwait(false);
            if (matches.Count > 0)
            {
                long totalBytes = matches.Sum(m => m.SizeBytes);
                var severity = totalBytes >= 5L * 1024 * 1024 * 1024 ? AlertSeverity.Warning : AlertSeverity.Info;

                alerts.Add(new DiskAlert(
                    Id: $"rule_{rule.Id}_{DateTimeOffset.UtcNow:yyyyMMdd}",
                    Type: AlertType.OldFilesInWatchedFolder,
                    Severity: severity,
                    Title: $"Arquivos antigos em {rule.Name}",
                    Message: $"Encontrados {matches.Count} arquivos antigos em \"{rule.FolderPath}\" ocupando {ByteFormatter.Format(totalBytes)}.",
                    TargetPath: rule.FolderPath,
                    ImpactBytes: totalBytes,
                    CreatedAt: DateTimeOffset.UtcNow,
                    IsAcknowledged: false,
                    MatchedItems: matches));
            }

            // Folder max size check
            if (rule.FolderMaxTotalBytes.HasValue && Directory.Exists(rule.FolderPath))
            {
                long folderTotal = CalculateFolderSizeSafely(rule.FolderPath);
                if (folderTotal > rule.FolderMaxTotalBytes.Value)
                {
                    alerts.Add(new DiskAlert(
                        Id: $"folder_limit_{rule.Id}_{DateTimeOffset.UtcNow:yyyyMMdd}",
                        Type: AlertType.FolderSizeExceeded,
                        Severity: AlertSeverity.Warning,
                        Title: $"Limite excedido: {rule.Name}",
                        Message: $"A pasta \"{rule.FolderPath}\" atingiu {ByteFormatter.Format(folderTotal)}, superando o limite configurado de {ByteFormatter.Format(rule.FolderMaxTotalBytes.Value)}.",
                        TargetPath: rule.FolderPath,
                        ImpactBytes: folderTotal,
                        CreatedAt: DateTimeOffset.UtcNow,
                        IsAcknowledged: false,
                        MatchedItems: Array.Empty<WatchMatchItem>()));
                }
            }
        }

        // 4. Check %TEMP% + Recycle Bin bloat (> 5 GB)
        ct.ThrowIfCancellationRequested();
        long recycleBinBytes = GetRecycleBinSizeBytes();
        long tempBytes = GetTempDirectorySizeBytes();
        long combinedBloat = recycleBinBytes + tempBytes;
        const long bloatThreshold = 5L * 1024 * 1024 * 1024; // 5 GB

        if (combinedBloat > bloatThreshold)
        {
            string tempPath = Path.GetTempPath();
            bool isSnoozed = await _db.IsPathSnoozedAsync(tempPath, ct).ConfigureAwait(false)
                          || await _db.IsPathSnoozedAsync("$Recycle.Bin", ct).ConfigureAwait(false);

            if (!isSnoozed)
            {
                alerts.Add(new DiskAlert(
                    Id: $"bloat_temp_recycle_{DateTimeOffset.UtcNow:yyyyMMdd}",
                    Type: AlertType.TempAndRecycleBloat,
                    Severity: AlertSeverity.Warning,
                    Title: "Acúmulo de Lixeira e Temporários",
                    Message: $"A Lixeira ({ByteFormatter.Format(recycleBinBytes)}) e pastas temporárias ({ByteFormatter.Format(tempBytes)}) estão acumulando {ByteFormatter.Format(combinedBloat)}. Considere uma limpeza.",
                    TargetPath: tempPath,
                    ImpactBytes: combinedBloat,
                    CreatedAt: DateTimeOffset.UtcNow,
                    IsAcknowledged: false,
                    MatchedItems: Array.Empty<WatchMatchItem>()));
            }
        }

        return alerts;
    }

    public async Task<IReadOnlyList<WatchMatchItem>> EvaluateFolderRuleAsync(
        WatchRule rule,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rule.FolderPath) || !Directory.Exists(rule.FolderPath))
            return Array.Empty<WatchMatchItem>();

        if (await _db.IsPathSnoozedAsync(rule.FolderPath, ct).ConfigureAwait(false))
            return Array.Empty<WatchMatchItem>();

        var matches = new List<WatchMatchItem>();
        var queue = new Queue<string>();
        queue.Enqueue(rule.FolderPath);

        var filterSet = rule.ExtensionFilters != null && rule.ExtensionFilters.Length > 0
            ? new HashSet<string>(rule.ExtensionFilters.Select(e => e.StartsWith('.') ? e.ToLowerInvariant() : "." + e.ToLowerInvariant()), StringComparer.OrdinalIgnoreCase)
            : null;

        var now = DateTimeOffset.UtcNow;

        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string currentDir = queue.Dequeue();

            // Enumerate subdirectories safely, skipping reparse points (junctions/symlinks)
            try
            {
                var dirInfo = new DirectoryInfo(currentDir);
                if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;

                foreach (var subDir in dirInfo.EnumerateDirectories())
                {
                    try
                    {
                        if ((subDir.Attributes & FileAttributes.ReparsePoint) != 0)
                            continue;

                        queue.Enqueue(subDir.FullName);
                    }
                    catch
                    {
                        // Access denied or skipped directory
                    }
                }
            }
            catch
            {
                continue;
            }

            // Enumerate files safely
            IEnumerable<FileInfo> files;
            try
            {
                files = new DirectoryInfo(currentDir).EnumerateFiles();
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    var attr = file.Attributes;

                    // Skip reparse points and symlinks
                    if ((attr & FileAttributes.ReparsePoint) != 0)
                        continue;

                    // Skip cloud placeholders (offline / recall on data access / recall on open)
                    if ((attr & FileAttributes.Offline) != 0)
                        continue;
                    if (((int)attr & 0x00100000 /* FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS */) != 0)
                        continue;
                    if (((int)attr & 0x00040000 /* FILE_ATTRIBUTE_RECALL_ON_OPEN */) != 0)
                        continue;

                    // Size filter
                    if (file.Length < rule.MinFileSizeBytes)
                        continue;

                    // Extension filter
                    if (filterSet != null)
                    {
                        string ext = file.Extension.ToLowerInvariant();
                        if (!filterSet.Contains(ext))
                            continue;
                    }

                    // Age calculation
                    var modifiedUtc = file.LastWriteTimeUtc;
                    var createdUtc = file.CreationTimeUtc;
                    var lastTouch = modifiedUtc > createdUtc ? modifiedUtc : createdUtc;
                    int ageDays = (int)(now - lastTouch).TotalDays;

                    if (ageDays < rule.MaxAgeDays)
                        continue;

                    // Check if specific file is snoozed
                    if (await _db.IsPathSnoozedAsync(file.FullName, ct).ConfigureAwait(false))
                        continue;

                    matches.Add(new WatchMatchItem(
                        FullPath: file.FullName,
                        Name: file.Name,
                        SizeBytes: file.Length,
                        LastModifiedAt: new DateTimeOffset(modifiedUtc, TimeSpan.Zero).ToLocalTime(),
                        CreatedAt: new DateTimeOffset(createdUtc, TimeSpan.Zero).ToLocalTime(),
                        AgeDays: ageDays));
                }
                catch
                {
                    // Skip files that cannot be queried
                }
            }
        }

        matches.Sort((a, b) => b.SizeBytes.CompareTo(a.SizeBytes));
        return matches;
    }

    private static long CalculateFolderSizeSafely(string folderPath)
    {
        long total = 0;
        var queue = new Queue<string>();
        queue.Enqueue(folderPath);

        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            try
            {
                var dir = new DirectoryInfo(current);
                if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;

                foreach (var sub in dir.EnumerateDirectories())
                {
                    if ((sub.Attributes & FileAttributes.ReparsePoint) == 0)
                        queue.Enqueue(sub.FullName);
                }

                foreach (var f in dir.EnumerateFiles())
                {
                    if ((f.Attributes & FileAttributes.ReparsePoint) == 0)
                    {
                        total += f.Length;
                    }
                }
            }
            catch
            {
                // Ignore inaccessible directories
            }
        }

        return total;
    }

    private static long GetTempDirectorySizeBytes()
    {
        long total = 0;
        string userTemp = Path.GetTempPath();
        if (Directory.Exists(userTemp))
            total += CalculateFolderSizeSafely(userTemp);

        string winTemp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
        if (Directory.Exists(winTemp))
            total += CalculateFolderSizeSafely(winTemp);

        return total;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string? pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    private static long GetRecycleBinSizeBytes()
    {
        try
        {
            var rbInfo = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
            int hr = SHQueryRecycleBinW(null, ref rbInfo);
            if (hr == 0 && rbInfo.i64Size > 0)
            {
                return rbInfo.i64Size;
            }
        }
        catch
        {
            // fallback: return 0
        }

        return 0;
    }
}
