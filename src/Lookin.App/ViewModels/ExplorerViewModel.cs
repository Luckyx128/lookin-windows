using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lookin.App.Services;
using Lookin.Core.Models;

namespace Lookin.App.ViewModels;

public partial class ExplorerViewModel : ObservableObject
{
    [ObservableProperty]
    private ObservableCollection<DriveOverview> _drives = new();

    [ObservableProperty]
    private DriveOverview? _selectedDrive;

    [ObservableProperty]
    private ScanMode _selectedScanMode = ScanMode.Auto;

    [ObservableProperty]
    private bool _isLogicalSize;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private ObservableCollection<BreadcrumbItem> _breadcrumbs = new();

    [ObservableProperty]
    private int _currentDirectoryIndex;

    [ObservableProperty]
    private int? _selectedNodeIndex;

    [ObservableProperty]
    private ScanNodeDisplayItem? _selectedItem;

    [ObservableProperty]
    private ObservableCollection<ScanNodeDisplayItem> _currentChildren = new();

    [ObservableProperty]
    private ScanResult? _currentScanResult;

    [ObservableProperty]
    private bool _isScanning;

    [ObservableProperty]
    private string _scanStatus = "Selecione um disco e clique em Varrer.";

    [ObservableProperty]
    private double? _scanPercent;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _isConfirmDeleteOpen;

    [ObservableProperty]
    private string _confirmDeleteTitle = string.Empty;

    [ObservableProperty]
    private string _confirmDeleteMessage = string.Empty;

    private string? _pendingDeletePath;

    public ExplorerViewModel()
    {
    }

    public async Task InitializeAsync()
    {
        await LoadDrivesAsync();
        if (AppServices.LastScanResult != null)
        {
            SetScanResult(AppServices.LastScanResult);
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
                SelectedDrive = Drives[0];
        }
        catch (Exception ex)
        {
            StatusMessage = $"Erro ao carregar discos: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task StartScanAsync()
    {
        if (SelectedDrive == null || IsScanning) return;

        IsScanning = true;
        ScanPercent = null;
        ScanStatus = SelectedScanMode == ScanMode.NtfsMftTurbo
            ? "Executando Varredura Turbo NTFS $MFT..."
            : "Mapeando estrutura de arquivos com FindFirstFileExW...";

        var progress = new Progress<ScanProgress>(p =>
        {
            ScanPercent = p.PercentEstimate;
            ScanStatus = $"Mapeando: {p.FilesScanned:N0} arquivos ({p.FilesPerSecond:N0}/s) - {ByteFormatter.Format(p.BytesAccounted)}";
        });

        try
        {
            var result = await AppServices.Scanner.ScanAsync(SelectedDrive.RootPath, SelectedScanMode, progress);
            AppServices.RecordScanResult(result);
            SetScanResult(result);
            await AppServices.Database.SaveScanSnapshotAsync(result);
            ScanStatus = $"Pronto ({result.Nodes.Length:N0} itens em {result.Duration.TotalSeconds:N1}s)";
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

    public void SetScanResult(ScanResult result)
    {
        CurrentScanResult = result;
        CurrentDirectoryIndex = 0;
        SelectedNodeIndex = null;
        SelectedItem = null;
        BuildBreadcrumbs();
        RefreshChildren();
    }

    partial void OnSelectedDriveChanged(DriveOverview? value)
    {
        if (value != null && AppServices.ScansByDrive.TryGetValue(value.DriveLetter, out var cachedScan))
        {
            SetScanResult(cachedScan);
        }
        else if (value != null && AppServices.LastScanResult != null &&
                 string.Equals(AppServices.LastScanResult.Drive.DriveLetter, value.DriveLetter, StringComparison.OrdinalIgnoreCase))
        {
            SetScanResult(AppServices.LastScanResult);
        }
    }

    partial void OnIsLogicalSizeChanged(bool value)
    {
        RefreshChildren();
    }

    partial void OnSearchQueryChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            RefreshChildren();
        }
        else
        {
            ExecuteSearch(value);
        }
    }

    private void ExecuteSearch(string query)
    {
        if (CurrentScanResult == null) return;

        var matches = CurrentScanResult.Search(query, maxResults: 150, underDirectoryIndex: CurrentDirectoryIndex);
        CurrentChildren.Clear();

        long parentTotal = 0;
        foreach (var idx in matches)
        {
            ref readonly var node = ref CurrentScanResult.GetNode(idx);
            parentTotal += IsLogicalSize ? node.LogicalSize : node.SizeOnDisk;
        }
        if (parentTotal <= 0) parentTotal = 1;

        foreach (var idx in matches)
        {
            CurrentChildren.Add(CreateDisplayItem(idx, parentTotal));
        }
    }

    public void NavigateToDirectory(int nodeIndex)
    {
        if (CurrentScanResult == null || nodeIndex < 0 || nodeIndex >= CurrentScanResult.Nodes.Length)
            return;

        ref readonly var node = ref CurrentScanResult.GetNode(nodeIndex);
        if (node.IsDirectory)
        {
            CurrentDirectoryIndex = nodeIndex;
            SelectedNodeIndex = nodeIndex;
            BuildBreadcrumbs();
            RefreshChildren();
        }
    }

    [RelayCommand]
    public void NavigateBack()
    {
        if (CurrentScanResult == null || CurrentDirectoryIndex <= 0)
            return;

        ref readonly var node = ref CurrentScanResult.GetNode(CurrentDirectoryIndex);
        if (node.ParentIndex >= 0)
        {
            NavigateToDirectory(node.ParentIndex);
        }
    }

    public void BreadcrumbClicked(BreadcrumbItem item)
    {
        NavigateToDirectory(item.NodeIndex);
    }

    public void SelectNode(int nodeIndex)
    {
        if (CurrentScanResult == null || nodeIndex < 0 || nodeIndex >= CurrentScanResult.Nodes.Length)
            return;

        SelectedNodeIndex = nodeIndex;
        long parentTotal = CurrentScanResult.Nodes[CurrentDirectoryIndex].SizeOnDisk;
        if (parentTotal <= 0) parentTotal = 1;

        SelectedItem = CreateDisplayItem(nodeIndex, parentTotal);

        // Atualizar isSelected na lista
        foreach (var child in CurrentChildren)
        {
            child.IsSelected = child.NodeIndex == nodeIndex;
        }
    }

    private void BuildBreadcrumbs()
    {
        Breadcrumbs.Clear();
        if (CurrentScanResult == null) return;

        var stack = new Stack<BreadcrumbItem>();
        int cur = CurrentDirectoryIndex;

        while (cur >= 0 && cur < CurrentScanResult.Nodes.Length)
        {
            ref readonly var node = ref CurrentScanResult.GetNode(cur);
            string name = string.IsNullOrEmpty(node.Name) ? CurrentScanResult.RootPath : node.Name;
            stack.Push(new BreadcrumbItem
            {
                Name = name,
                NodeIndex = cur,
                FullPath = CurrentScanResult.GetFullPath(cur)
            });

            cur = node.ParentIndex;
        }

        while (stack.Count > 0)
        {
            Breadcrumbs.Add(stack.Pop());
        }
    }

    public void RefreshChildren()
    {
        CurrentChildren.Clear();
        if (CurrentScanResult == null || CurrentScanResult.Nodes.Length == 0)
            return;

        int parentIdx = CurrentDirectoryIndex;
        var children = CurrentScanResult.GetChildren(parentIdx, sortBySizeDesc: true);

        long parentTotal = 0;
        bool logical = IsLogicalSize;

        foreach (var childIdx in children)
        {
            ref readonly var node = ref CurrentScanResult.GetNode(childIdx);
            parentTotal += logical ? node.LogicalSize : node.SizeOnDisk;
        }
        if (parentTotal <= 0) parentTotal = 1;

        foreach (var childIdx in children)
        {
            CurrentChildren.Add(CreateDisplayItem(childIdx, parentTotal));
        }
    }

    private ScanNodeDisplayItem CreateDisplayItem(int nodeIndex, long parentTotal)
    {
        ref readonly var node = ref CurrentScanResult!.GetNode(nodeIndex);
        var meta = CategoryClassifier.GetMetadata(node.Category);
        long sz = IsLogicalSize ? node.LogicalSize : node.SizeOnDisk;

        return new ScanNodeDisplayItem
        {
            NodeIndex = nodeIndex,
            Name = string.IsNullOrEmpty(node.Name) ? CurrentScanResult.RootPath : node.Name,
            FullPath = CurrentScanResult.GetFullPath(nodeIndex),
            IsDirectory = node.IsDirectory,
            Category = node.Category,
            CategoryName = meta.DisplayName,
            CategoryColorHex = meta.ColorHex,
            SizeOnDisk = node.SizeOnDisk,
            LogicalSize = node.LogicalSize,
            FormattedSizeOnDisk = ByteFormatter.Format(node.SizeOnDisk),
            FormattedLogicalSize = ByteFormatter.Format(node.LogicalSize),
            Percentage = parentTotal > 0 ? (double)sz / parentTotal * 100.0 : 0.0,
            ModifiedDate = new DateTimeOffset(node.ModifiedUtcTicks, TimeSpan.Zero).ToLocalTime(),
            IsCloud = node.IsCloudPlaceholder,
            IsCompressed = node.IsCompressed,
            IsSparse = node.IsSparse,
            IsProtected = node.IsProtected,
            IsSelected = SelectedNodeIndex == nodeIndex
        };
    }

    [RelayCommand]
    public void OpenInExplorer(string? path)
    {
        string? targetPath = path ?? (SelectedNodeIndex.HasValue ? CurrentScanResult?.GetFullPath(SelectedNodeIndex.Value) : null);
        if (string.IsNullOrEmpty(targetPath) || (!File.Exists(targetPath) && !Directory.Exists(targetPath)))
            return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = Directory.Exists(targetPath) ? $"\"{targetPath}\"" : $"/select,\"{targetPath}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"Não foi possível abrir o Explorador: {ex.Message}";
        }
    }

    [RelayCommand]
    public void CopyPath(string? path)
    {
        string? targetPath = path ?? (SelectedNodeIndex.HasValue ? CurrentScanResult?.GetFullPath(SelectedNodeIndex.Value) : null);
        if (!string.IsNullOrEmpty(targetPath))
        {
            Clipboard.SetText(targetPath);
            StatusMessage = "Caminho copiado para a área de transferência.";
        }
    }

    [RelayCommand]
    public void RequestDelete(int? nodeIndex)
    {
        int idx = nodeIndex ?? SelectedNodeIndex ?? -1;
        if (CurrentScanResult == null || idx < 0 || idx >= CurrentScanResult.Nodes.Length)
            return;

        string fullPath = CurrentScanResult.GetFullPath(idx);
        ref readonly var node = ref CurrentScanResult.GetNode(idx);

        var safety = AppServices.SafetyGuard.EvaluatePath(fullPath);
        if (safety.Level == PathSafetyLevel.BlockedSystemCritical)
        {
            StatusMessage = $"Ação bloqueada: {safety.Reason}";
            MessageBox.Show(
                $"Este item é crítico para o funcionamento do sistema e não pode ser excluído.\n\nMotivo: {safety.Reason}\nCaminho: {fullPath}",
                "Proteção de Segurança Lookin",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        _pendingDeletePath = fullPath;
        string itemType = node.IsDirectory ? "a pasta inteira" : "o arquivo";
        string size = ByteFormatter.Format(node.SizeOnDisk);

        ConfirmDeleteTitle = "Confirmar Envio para a Lixeira";
        ConfirmDeleteMessage = $"Deseja mover {itemType} '{node.Name}' ({size}) para a Lixeira do Windows?\n\nCaminho: {fullPath}";
        IsConfirmDeleteOpen = true;
    }

    [RelayCommand]
    public async Task ConfirmDeleteAsync()
    {
        IsConfirmDeleteOpen = false;
        if (string.IsNullOrEmpty(_pendingDeletePath)) return;

        try
        {
            var res = await AppServices.Cleaner.DeletePathsAsync(new[] { _pendingDeletePath }, moveToRecycleBin: true);
            if (res.DeletedCount > 0)
            {
                StatusMessage = $"Item movido para a Lixeira com sucesso ({ByteFormatter.Format(res.FreedBytes)} liberados).";
                // Atualizar filhos
                RefreshChildren();
            }
            else if (res.Errors.Count > 0)
            {
                StatusMessage = $"Falha ao excluir: {string.Join("; ", res.Errors)}";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Erro ao excluir: {ex.Message}";
        }
        finally
        {
            _pendingDeletePath = null;
        }
    }

    [RelayCommand]
    public void CancelDelete()
    {
        IsConfirmDeleteOpen = false;
        _pendingDeletePath = null;
    }
}
