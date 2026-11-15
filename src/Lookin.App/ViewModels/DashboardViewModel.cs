using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lookin.App.Services;
using Lookin.Core.Models;
using Lookin.Monitor.Contracts;

namespace Lookin.App.ViewModels;

public partial class DashboardViewModel : ObservableObject
{
    [ObservableProperty]
    private ObservableCollection<DriveOverview> _drives = new();

    [ObservableProperty]
    private DriveOverview? _selectedDrive;

    [ObservableProperty]
    private ObservableCollection<DiskAlert> _activeAlerts = new();

    [ObservableProperty]
    private int _activeAlertsCount;

    [ObservableProperty]
    private bool _hasActiveAlerts;

    [ObservableProperty]
    private ObservableCollection<CategorySummary> _categoryBreakdown = new();

    [ObservableProperty]
    private bool _hasCategoryBreakdown;

    [ObservableProperty]
    private ObservableCollection<FolderSummary> _topFolders = new();

    [ObservableProperty]
    private ObservableCollection<ScanNodeDisplayItem> _topFiles = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsScanIndeterminate))]
    private bool _isScanning;

    [ObservableProperty]
    private string _scanStatus = "Pronto";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsScanIndeterminate))]
    private double? _scanPercent;

    public bool IsScanIndeterminate => IsScanning && !ScanPercent.HasValue;

    [ObservableProperty]
    private long _protectedGapBytes;

    [ObservableProperty]
    private long _vssUsedBytes;

    [ObservableProperty]
    private string _formattedTotal = "0 B";

    [ObservableProperty]
    private string _formattedUsed = "0 B";

    [ObservableProperty]
    private string _formattedFree = "0 B";

    [ObservableProperty]
    private string _formattedProtectedGap = "0 B";

    [ObservableProperty]
    private string _formattedVss = "0 B";

    [ObservableProperty]
    private string _driveBadge = "NTFS";

    public Action<string, object?>? RequestNavigate { get; set; }

    public DashboardViewModel()
    {
    }

    public async Task InitializeAsync()
    {
        await LoadDrivesAsync();
        await LoadAlertsAsync();

        if (AppServices.LastScanResult != null)
        {
            ApplyScanResult(AppServices.LastScanResult);
        }
    }

    [RelayCommand]
    public async Task LoadDrivesAsync()
    {
        try
        {
            var driveList = await AppServices.VolumeDiscovery.GetDrivesAsync();
            Drives.Clear();
            foreach (var d in driveList)
            {
                Drives.Add(d);
            }

            if (SelectedDrive == null && Drives.Count > 0)
            {
                SelectedDrive = Drives[0];
            }
            else if (SelectedDrive != null)
            {
                SelectedDrive = Drives.FirstOrDefault(x => x.DriveLetter == SelectedDrive.DriveLetter) ?? Drives.FirstOrDefault();
            }

            UpdateDriveMetrics();
            AppServices.Tray.UpdateStatus(Drives, ActiveAlertsCount);
        }
        catch (Exception ex)
        {
            ScanStatus = $"Erro ao carregar discos: {ex.Message}";
        }
    }

    partial void OnSelectedDriveChanged(DriveOverview? value)
    {
        UpdateDriveMetrics();
        if (value != null && AppServices.ScansByDrive.TryGetValue(value.DriveLetter, out var cachedScan))
        {
            ApplyScanResult(cachedScan);
        }
        else if (value != null && AppServices.LastScanResult != null &&
                 string.Equals(AppServices.LastScanResult.Drive.DriveLetter, value.DriveLetter, StringComparison.OrdinalIgnoreCase))
        {
            ApplyScanResult(AppServices.LastScanResult);
        }
    }

    private void UpdateDriveMetrics()
    {
        if (SelectedDrive == null)
        {
            FormattedTotal = "0 B";
            FormattedUsed = "0 B";
            FormattedFree = "0 B";
            FormattedProtectedGap = "0 B";
            FormattedVss = "0 B";
            DriveBadge = "N/A";
            return;
        }

        FormattedTotal = ByteFormatter.Format(SelectedDrive.TotalBytes);
        FormattedUsed = ByteFormatter.Format(SelectedDrive.UsedBytes);
        FormattedFree = ByteFormatter.Format(SelectedDrive.FreeBytes);

        ProtectedGapBytes = Math.Max(0, SelectedDrive.UsedBytes - (AppServices.LastScanResult?.AccountedOnDiskBytes ?? SelectedDrive.UsedBytes));
        FormattedProtectedGap = ByteFormatter.Format(ProtectedGapBytes);

        VssUsedBytes = SelectedDrive.ShadowStorageUsedBytes > 0 ? SelectedDrive.ShadowStorageUsedBytes : 0;
        FormattedVss = ByteFormatter.Format(VssUsedBytes);

        string media = !string.IsNullOrEmpty(SelectedDrive.MediaType) ? SelectedDrive.MediaType : "Disco";
        DriveBadge = $"{media} • {SelectedDrive.FileSystem} • {(SelectedDrive.IsNtfs ? "Suporta MFT" : "Padrão")}";
    }

    [RelayCommand]
    public async Task LoadAlertsAsync()
    {
        try
        {
            var alerts = await AppServices.Database.GetAlertsAsync(includeAcknowledged: false);
            ActiveAlerts.Clear();
            foreach (var a in alerts)
            {
                ActiveAlerts.Add(a);
            }
            ActiveAlertsCount = ActiveAlerts.Count;
            HasActiveAlerts = ActiveAlertsCount > 0;
            AppServices.Tray.UpdateStatus(Drives, ActiveAlertsCount);
        }
        catch
        {
            // Erro não impeditivo
        }
    }

    [RelayCommand]
    public async Task ScanNowAsync()
    {
        if (SelectedDrive == null || IsScanning) return;
        await ExecuteScanAsync(SelectedDrive.RootPath, ScanMode.Auto);
    }

    [RelayCommand]
    public async Task ScanAllDrivesAsync()
    {
        if (IsScanning) return;
        var fixedDrives = Drives.Where(d => d.IsReady && d.DriveType == DriveType.Fixed).ToList();
        if (fixedDrives.Count == 0) return;

        IsScanning = true;
        ScanPercent = null;

        try
        {
            for (int i = 0; i < fixedDrives.Count; i++)
            {
                var drive = fixedDrives[i];
                ScanStatus = $"Varrendo disco {drive.DriveLetter} ({i + 1}/{fixedDrives.Count})...";

                var progress = new Progress<ScanProgress>(p =>
                {
                    ScanPercent = p.PercentEstimate;
                    ScanStatus = $"[{drive.DriveLetter}] Varrendo: {p.FilesScanned:N0} arquivos ({p.FilesPerSecond:N0}/s)";
                });

                var result = await AppServices.Scanner.ScanAsync(drive.RootPath, ScanMode.Auto, progress);
                AppServices.RecordScanResult(result);
                await AppServices.Database.SaveScanSnapshotAsync(result);

                if (SelectedDrive != null && string.Equals(SelectedDrive.DriveLetter, drive.DriveLetter, StringComparison.OrdinalIgnoreCase))
                {
                    ApplyScanResult(result);
                }
            }

            ScanStatus = $"Todos os {fixedDrives.Count} discos foram varridos com sucesso!";

            // Reavaliar regras de vigilância
            var alerts = await AppServices.RuleEvaluator.EvaluateAllRulesAsync(Drives);
            if (alerts.Count > 0)
            {
                await AppServices.Database.SaveAlertsAsync(alerts);
                await LoadAlertsAsync();
            }
        }
        catch (Exception ex)
        {
            ScanStatus = $"Erro ao varrer todos os discos: {ex.Message}";
        }
        finally
        {
            IsScanning = false;
        }
    }

    [RelayCommand]
    public async Task ScanTurboAdminAsync()
    {
        if (SelectedDrive == null || IsScanning) return;
        await ExecuteScanAsync(SelectedDrive.RootPath, ScanMode.NtfsMftTurbo);
    }

    private async Task ExecuteScanAsync(string rootPath, ScanMode mode)
    {
        IsScanning = true;
        ScanPercent = null;
        ScanStatus = mode == ScanMode.NtfsMftTurbo ? "Executando Varredura Turbo NTFS $MFT..." : "Varrendo arquivos em modo rápido...";

        var progress = new Progress<ScanProgress>(p =>
        {
            ScanPercent = p.PercentEstimate;
            ScanStatus = $"Varrendo: {p.FilesScanned:N0} arquivos ({p.FilesPerSecond:N0}/s) - {ByteFormatter.Format(p.BytesAccounted)}";
        });

        try
        {
            var result = await AppServices.Scanner.ScanAsync(rootPath, mode, progress);
            AppServices.RecordScanResult(result);
            ApplyScanResult(result);
            await AppServices.Database.SaveScanSnapshotAsync(result);
            ScanStatus = $"Varredura concluída em {result.Duration.TotalSeconds:N1}s! {result.Nodes.Length:N0} itens mapeados.";

            // Reavaliar regras de vigilância
            var alerts = await AppServices.RuleEvaluator.EvaluateAllRulesAsync(Drives);
            if (alerts.Count > 0)
            {
                await AppServices.Database.SaveAlertsAsync(alerts);
                await LoadAlertsAsync();
            }
        }
        catch (Exception ex)
        {
            ScanStatus = $"Erro na varredura: {ex.Message}";
        }
        finally
        {
            IsScanning = false;
        }
    }

    public void ApplyScanResult(ScanResult result)
    {
        ProtectedGapBytes = result.ProtectedGapBytes;
        FormattedProtectedGap = ByteFormatter.Format(ProtectedGapBytes);

        // Atualizar categorias
        var breakdown = result.GetCategoryBreakdown();
        CategoryBreakdown.Clear();
        foreach (var item in breakdown.Values.OrderByDescending(x => x.SizeOnDisk))
        {
            CategoryBreakdown.Add(item);
        }
        HasCategoryBreakdown = CategoryBreakdown.Count > 0;

        // Atualizar maiores pastas
        var folders = result.GetTopFolders(maxCount: 10, minDepth: 1, maxDepth: 3);
        TopFolders.Clear();
        foreach (var f in folders)
        {
            TopFolders.Add(f);
        }

        // Atualizar maiores arquivos
        var topFilesIndices = result.GetTopLargestFiles(maxCount: 10);
        TopFiles.Clear();
        long totalOnDisk = result.AccountedOnDiskBytes > 0 ? result.AccountedOnDiskBytes : 1;

        foreach (var idx in topFilesIndices)
        {
            ref readonly var node = ref result.GetNode(idx);
            var meta = CategoryClassifier.GetMetadata(node.Category);
            TopFiles.Add(new ScanNodeDisplayItem
            {
                NodeIndex = idx,
                Name = node.Name,
                FullPath = result.GetFullPath(idx),
                IsDirectory = false,
                Category = node.Category,
                CategoryName = meta.DisplayName,
                CategoryColorHex = meta.ColorHex,
                SizeOnDisk = node.SizeOnDisk,
                LogicalSize = node.LogicalSize,
                FormattedSizeOnDisk = ByteFormatter.Format(node.SizeOnDisk),
                FormattedLogicalSize = ByteFormatter.Format(node.LogicalSize),
                Percentage = (double)node.SizeOnDisk / totalOnDisk * 100.0,
                ModifiedDate = new DateTimeOffset(node.ModifiedUtcTicks, TimeSpan.Zero).ToLocalTime(),
                IsCloud = node.IsCloudPlaceholder,
                IsCompressed = node.IsCompressed,
                IsSparse = node.IsSparse,
                IsProtected = node.IsProtected
            });
        }
    }

    [RelayCommand]
    public void GoToExplorer()
    {
        RequestNavigate?.Invoke("Explorer", null);
    }

    [RelayCommand]
    public void GoToAlerts()
    {
        RequestNavigate?.Invoke("Monitor", null);
    }
}
