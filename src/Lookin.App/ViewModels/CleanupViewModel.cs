using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lookin.App.Services;
using Lookin.Cleanup.Contracts;
using Lookin.Core.Models;

namespace Lookin.App.ViewModels;

public partial class CleanupViewModel : ObservableObject
{
    [ObservableProperty]
    private int _selectedTabIndex;

    // --- Tab 0: Space Hogs ---
    [ObservableProperty]
    private ObservableCollection<SpaceHogCandidate> _safeCandidates = new();

    [ObservableProperty]
    private ObservableCollection<SpaceHogCandidate> _reviewCandidates = new();

    [ObservableProperty]
    private ObservableCollection<SpaceHogCandidate> _systemCandidates = new();

    [ObservableProperty]
    private long _totalReclaimableBytes;

    [ObservableProperty]
    private string _formattedTotalReclaimable = "0 B";

    [ObservableProperty]
    private bool _isScanningSpaceHogs;

    [ObservableProperty]
    private bool _isCleaning;

    // --- Tab 1: Arquivos Gigantes e Antigos ---
    [ObservableProperty]
    private ObservableCollection<ScanNodeDisplayItem> _largeFiles = new();

    [ObservableProperty]
    private ObservableCollection<ScanNodeDisplayItem> _oldFiles = new();

    [ObservableProperty]
    private int _largeFilesMinMb = 500;

    [ObservableProperty]
    private int _oldFilesMinDays = 90;

    // --- Tab 2: Duplicatas ---
    [ObservableProperty]
    private ObservableCollection<DuplicateGroupDisplayItem> _duplicateGroups = new();

    [ObservableProperty]
    private long _totalWastedDuplicateBytes;

    [ObservableProperty]
    private string _formattedWastedDuplicates = "0 B";

    [ObservableProperty]
    private bool _isScanningDuplicates;

    [ObservableProperty]
    private string _duplicateScanProgress = string.Empty;

    // --- Tab 3: Diagnóstico de Sistema & VMs ---
    [ObservableProperty]
    private ObservableCollection<SpaceHogCandidate> _systemVmItems = new();

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    public CleanupViewModel()
    {
    }

    public async Task InitializeAsync()
    {
        await ScanSpaceHogsAsync();
        RefreshLargeAndOldFiles();
    }

    [RelayCommand]
    public async Task ScanSpaceHogsAsync()
    {
        if (IsScanningSpaceHogs) return;
        IsScanningSpaceHogs = true;
        StatusMessage = "Detectando devoradores de espaço (Space Hogs)...";

        try
        {
            var allScans = AppServices.ScansByDrive.Values.ToList();
            var scans = allScans.Count > 0 ? allScans : (AppServices.LastScanResult != null ? new List<ScanResult> { AppServices.LastScanResult } : null);
            var list = await AppServices.SpaceHogs.DetectAsync(scans);

            SafeCandidates.Clear();
            ReviewCandidates.Clear();
            SystemCandidates.Clear();
            SystemVmItems.Clear();

            long total = 0;

            foreach (var item in list)
            {
                total += item.ReclaimableBytes;
                switch (item.Safety)
                {
                    case SpaceHogSafety.SafeToClean:
                        SafeCandidates.Add(item);
                        break;
                    case SpaceHogSafety.ReviewRecommended:
                        ReviewCandidates.Add(item);
                        break;
                    case SpaceHogSafety.SystemManagedInfoOnly:
                        SystemCandidates.Add(item);
                        if (item.CategoryName.Contains("VM", StringComparison.OrdinalIgnoreCase) ||
                            item.CategoryName.Contains("Sistema", StringComparison.OrdinalIgnoreCase) ||
                            item.Title.Contains("VHDX", StringComparison.OrdinalIgnoreCase) ||
                            item.Title.Contains("Hiberfil", StringComparison.OrdinalIgnoreCase))
                        {
                            SystemVmItems.Add(item);
                        }
                        break;
                }
            }

            TotalReclaimableBytes = total;
            FormattedTotalReclaimable = ByteFormatter.Format(total);
            StatusMessage = $"Diagnóstico concluído: {ByteFormatter.Format(total)} passíveis de liberação.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Erro na detecção: {ex.Message}";
        }
        finally
        {
            IsScanningSpaceHogs = false;
        }
    }

    [RelayCommand]
    public async Task CleanCandidateAsync(SpaceHogCandidate? candidate)
    {
        if (candidate == null || candidate.TargetPaths.Count == 0 || IsCleaning) return;

        var confirm = MessageBox.Show(
            $"Deseja limpar '{candidate.Title}'?\n\n{candidate.Description}\nTamanho estimado: {ByteFormatter.Format(candidate.ReclaimableBytes)}",
            "Confirmar Limpeza",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        IsCleaning = true;
        StatusMessage = $"Limpando {candidate.Title}...";

        try
        {
            var res = await AppServices.Cleaner.DeletePathsAsync(candidate.TargetPaths, moveToRecycleBin: true);
            StatusMessage = $"Limpeza concluída: {res.DeletedCount} itens excluídos ({ByteFormatter.Format(res.FreedBytes)} liberados).";
            await ScanSpaceHogsAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Erro na limpeza: {ex.Message}";
        }
        finally
        {
            IsCleaning = false;
        }
    }

    [RelayCommand]
    public async Task CleanAllSafeCandidatesAsync()
    {
        if (SafeCandidates.Count == 0 || IsCleaning) return;

        long safeTotal = SafeCandidates.Sum(x => x.ReclaimableBytes);
        var confirm = MessageBox.Show(
            $"Deseja limpar todos os {SafeCandidates.Count} grupos seguros ({ByteFormatter.Format(safeTotal)})?\n\nItens como arquivos temporários e caches de navegadores serão enviados para a Lixeira.",
            "Limpeza Segura em Lote",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        IsCleaning = true;
        StatusMessage = "Executando limpeza dos itens seguros...";

        try
        {
            var allPaths = SafeCandidates.SelectMany(x => x.TargetPaths).ToList();
            var res = await AppServices.Cleaner.DeletePathsAsync(allPaths, moveToRecycleBin: true);
            StatusMessage = $"Limpeza segura concluída! {ByteFormatter.Format(res.FreedBytes)} liberados.";
            await ScanSpaceHogsAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Erro na limpeza em lote: {ex.Message}";
        }
        finally
        {
            IsCleaning = false;
        }
    }

    [RelayCommand]
    public async Task EmptyRecycleBinAsync()
    {
        var confirm = MessageBox.Show(
            "Tem certeza de que deseja esvaziar a Lixeira do Windows agora?",
            "Esvaziar Lixeira",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            var res = await AppServices.Cleaner.EmptyRecycleBinAsync();
            StatusMessage = $"Lixeira esvaziada ({ByteFormatter.Format(res.FreedBytes)} liberados permanentemente).";
            await ScanSpaceHogsAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Falha ao esvaziar Lixeira: {ex.Message}";
        }
    }

    [RelayCommand]
    public void RefreshLargeAndOldFiles()
    {
        var allScans = AppServices.ScansByDrive.Values.ToList();
        var scans = allScans.Count > 0 ? allScans : (AppServices.LastScanResult != null ? new List<ScanResult> { AppServices.LastScanResult } : new List<ScanResult>());
        if (scans.Count == 0)
        {
            StatusMessage = "Efetue uma varredura para visualizar arquivos gigantes e antigos.";
            return;
        }

        LargeFiles.Clear();
        OldFiles.Clear();

        long minLargeBytes = (long)LargeFilesMinMb * 1024 * 1024;
        var collectedLarge = new List<ScanNodeDisplayItem>();
        var collectedOld = new List<ScanNodeDisplayItem>();

        foreach (var scan in scans)
        {
            long scanTotal = scan.AccountedOnDiskBytes > 0 ? scan.AccountedOnDiskBytes : 1;

            // Arquivos Gigantes
            var largeIndices = scan.GetTopLargestFiles(maxCount: 100);
            foreach (var idx in largeIndices)
            {
                ref readonly var node = ref scan.GetNode(idx);
                if (node.SizeOnDisk < minLargeBytes) continue;

                var meta = CategoryClassifier.GetMetadata(node.Category);
                collectedLarge.Add(new ScanNodeDisplayItem
                {
                    NodeIndex = idx,
                    Name = node.Name,
                    FullPath = scan.GetFullPath(idx),
                    IsDirectory = false,
                    Category = node.Category,
                    CategoryName = meta.DisplayName,
                    CategoryColorHex = meta.ColorHex,
                    SizeOnDisk = node.SizeOnDisk,
                    LogicalSize = node.LogicalSize,
                    FormattedSizeOnDisk = ByteFormatter.Format(node.SizeOnDisk),
                    FormattedLogicalSize = ByteFormatter.Format(node.LogicalSize),
                    Percentage = (double)node.SizeOnDisk / scanTotal * 100.0,
                    ModifiedDate = new DateTimeOffset(node.ModifiedUtcTicks, TimeSpan.Zero).ToLocalTime(),
                    IsCloud = node.IsCloudPlaceholder,
                    IsCompressed = node.IsCompressed,
                    IsSparse = node.IsSparse,
                    IsProtected = node.IsProtected
                });
            }

            // Arquivos Antigos
            var oldIndices = scan.GetOldFiles(TimeSpan.FromDays(OldFilesMinDays), minSizeBytes: 10 * 1024 * 1024, maxCount: 100);
            foreach (var idx in oldIndices)
            {
                ref readonly var node = ref scan.GetNode(idx);
                var meta = CategoryClassifier.GetMetadata(node.Category);
                collectedOld.Add(new ScanNodeDisplayItem
                {
                    NodeIndex = idx,
                    Name = node.Name,
                    FullPath = scan.GetFullPath(idx),
                    IsDirectory = false,
                    Category = node.Category,
                    CategoryName = meta.DisplayName,
                    CategoryColorHex = meta.ColorHex,
                    SizeOnDisk = node.SizeOnDisk,
                    LogicalSize = node.LogicalSize,
                    FormattedSizeOnDisk = ByteFormatter.Format(node.SizeOnDisk),
                    FormattedLogicalSize = ByteFormatter.Format(node.LogicalSize),
                    Percentage = (double)node.SizeOnDisk / scanTotal * 100.0,
                    ModifiedDate = new DateTimeOffset(node.ModifiedUtcTicks, TimeSpan.Zero).ToLocalTime(),
                    IsCloud = node.IsCloudPlaceholder,
                    IsCompressed = node.IsCompressed,
                    IsSparse = node.IsSparse,
                    IsProtected = node.IsProtected
                });
            }
        }

        foreach (var item in collectedLarge.OrderByDescending(x => x.SizeOnDisk).Take(100))
        {
            LargeFiles.Add(item);
        }

        foreach (var item in collectedOld.OrderByDescending(x => x.SizeOnDisk).Take(100))
        {
            OldFiles.Add(item);
        }
    }

    [RelayCommand]
    public async Task DeleteLargeFileAsync(ScanNodeDisplayItem? item)
    {
        if (item == null) return;
        var confirm = MessageBox.Show(
            $"Deseja mover '{item.Name}' ({item.FormattedSizeOnDisk}) para a Lixeira?",
            "Confirmar Exclusão",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            await AppServices.Cleaner.DeletePathsAsync(new[] { item.FullPath }, moveToRecycleBin: true);
            LargeFiles.Remove(item);
            OldFiles.Remove(item);
            StatusMessage = $"'{item.Name}' movido para a Lixeira.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Erro: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task FindDuplicatesAsync()
    {
        var allScans = AppServices.ScansByDrive.Values.ToList();
        var scans = allScans.Count > 0 ? allScans : (AppServices.LastScanResult != null ? new List<ScanResult> { AppServices.LastScanResult } : null);
        if (scans == null || scans.Count == 0)
        {
            MessageBox.Show("Execute uma varredura primeiro para analisar duplicatas.", "Lookin", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        IsScanningDuplicates = true;
        DuplicateScanProgress = "Iniciando detecção em 2 estágios (Tamanho + SHA-256)...";

        var progress = new Progress<string>(msg => DuplicateScanProgress = msg);

        try
        {
            var groups = await AppServices.SpaceHogs.FindLargeDuplicatesAsync(scans, minFileSizeBytes: 5 * 1024 * 1024, maxGroups: 50, progress: progress);
            DuplicateGroups.Clear();

            long totalWasted = 0;
            foreach (var g in groups)
            {
                totalWasted += g.WastedBytes;
                DuplicateGroups.Add(new DuplicateGroupDisplayItem
                {
                    Hash = g.HashHex,
                    FileSize = g.FileSizeBytes,
                    FormattedSize = ByteFormatter.Format(g.FileSizeBytes),
                    WastedBytes = g.WastedBytes,
                    FormattedWasted = ByteFormatter.Format(g.WastedBytes),
                    FilePaths = g.FilePaths
                });
            }

            TotalWastedDuplicateBytes = totalWasted;
            FormattedWastedDuplicates = ByteFormatter.Format(totalWasted);
            DuplicateScanProgress = $"Concluído: {DuplicateGroups.Count} grupos de duplicatas ({FormattedWastedDuplicates} desperdiçados).";
        }
        catch (Exception ex)
        {
            DuplicateScanProgress = $"Falha ao buscar duplicatas: {ex.Message}";
        }
        finally
        {
            IsScanningDuplicates = false;
        }
    }

    [RelayCommand]
    public async Task DeleteDuplicatePathAsync(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;

        var confirm = MessageBox.Show(
            $"Deseja mover esta cópia duplicada para a Lixeira?\n\n{path}",
            "Excluir Cópia Duplicada",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            var res = await AppServices.Cleaner.DeletePathsAsync(new[] { path }, moveToRecycleBin: true);
            StatusMessage = $"Cópia enviada para a Lixeira ({ByteFormatter.Format(res.FreedBytes)} liberados).";
            await FindDuplicatesAsync();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Erro: {ex.Message}";
        }
    }

    [RelayCommand]
    public void CopyGuidanceCommand(string? command)
    {
        if (!string.IsNullOrEmpty(command))
        {
            Clipboard.SetText(command);
            StatusMessage = $"Comando copiado: {command}";
        }
    }
}
