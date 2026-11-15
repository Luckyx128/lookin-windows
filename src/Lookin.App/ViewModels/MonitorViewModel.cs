using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lookin.App.Services;
using Lookin.Core.Models;
using Lookin.Monitor.Contracts;

namespace Lookin.App.ViewModels;

public partial class MonitorViewModel : ObservableObject
{
    [ObservableProperty]
    private ObservableCollection<DiskAlert> _alerts = new();

    [ObservableProperty]
    private DiskAlert? _selectedAlert;

    [ObservableProperty]
    private ObservableCollection<WatchMatchItem> _selectedAlertMatches = new();

    [ObservableProperty]
    private ObservableCollection<WatchRule> _watchRules = new();

    [ObservableProperty]
    private WatchRule? _selectedWatchRule;

    [ObservableProperty]
    private ObservableCollection<DriveSnapshotRecord> _historyRecords = new();

    [ObservableProperty]
    private ObservableCollection<FolderGrowthDelta> _growthDeltas = new();

    [ObservableProperty]
    private bool _isRuleEditorOpen;

    [ObservableProperty]
    private string _editorRuleId = string.Empty;

    [ObservableProperty]
    private string _editorRuleName = string.Empty;

    [ObservableProperty]
    private string _editorFolderPath = string.Empty;

    [ObservableProperty]
    private int _editorMaxAgeDays = 30;

    [ObservableProperty]
    private int _editorMinFileMb = 50;

    [ObservableProperty]
    private string _editorExtensions = ".exe, .msi, .iso, .zip";

    [ObservableProperty]
    private int? _editorFolderMaxMb = 10000;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    public MonitorViewModel()
    {
    }

    public async Task InitializeAsync()
    {
        await LoadAlertsAsync();
        await LoadRulesAsync();
        await LoadHistoryAndGrowthAsync("C:");
    }

    [RelayCommand]
    public async Task LoadAlertsAsync()
    {
        try
        {
            var list = await AppServices.Database.GetAlertsAsync(includeAcknowledged: false);
            Alerts.Clear();
            foreach (var a in list)
            {
                Alerts.Add(a);
            }
            if (SelectedAlert == null && Alerts.Count > 0)
                SelectedAlert = Alerts[0];
        }
        catch (Exception ex)
        {
            StatusMessage = $"Erro ao carregar alertas: {ex.Message}";
        }
    }

    partial void OnSelectedAlertChanged(DiskAlert? value)
    {
        SelectedAlertMatches.Clear();
        if (value?.MatchedItems != null)
        {
            foreach (var item in value.MatchedItems)
            {
                SelectedAlertMatches.Add(item);
            }
        }
    }

    [RelayCommand]
    public async Task CleanAlertItemsAsync(DiskAlert? alert)
    {
        var targetAlert = alert ?? SelectedAlert;
        if (targetAlert == null) return;

        var paths = new List<string>();
        if (targetAlert.MatchedItems != null && targetAlert.MatchedItems.Count > 0)
        {
            paths.AddRange(targetAlert.MatchedItems.Select(x => x.FullPath));
        }
        else if (!string.IsNullOrEmpty(targetAlert.TargetPath))
        {
            paths.Add(targetAlert.TargetPath);
        }

        if (paths.Count == 0) return;

        var confirm = MessageBox.Show(
            $"Deseja mover {paths.Count} item(ns) ({ByteFormatter.Format(targetAlert.ImpactBytes)}) para a Lixeira?",
            "Limpeza de Alerta",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            var res = await AppServices.Cleaner.DeletePathsAsync(paths, moveToRecycleBin: true);
            await AppServices.Database.AcknowledgeAlertAsync(targetAlert.Id);
            await LoadAlertsAsync();
            StatusMessage = $"Itens limpos com sucesso ({ByteFormatter.Format(res.FreedBytes)} liberados).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Falha ao limpar itens: {ex.Message}";
        }
    }

    [RelayCommand]
    public void OpenAlertFolder(DiskAlert? alert)
    {
        var targetAlert = alert ?? SelectedAlert;
        if (targetAlert == null || string.IsNullOrEmpty(targetAlert.TargetPath)) return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{targetAlert.TargetPath}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"Não foi possível abrir a pasta: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task SnoozeAlertAsync(DiskAlert? alert)
    {
        var targetAlert = alert ?? SelectedAlert;
        if (targetAlert == null || string.IsNullOrEmpty(targetAlert.TargetPath)) return;

        try
        {
            await AppServices.Database.SnoozePathAsync(targetAlert.TargetPath, TimeSpan.FromDays(30));
            await AppServices.Database.AcknowledgeAlertAsync(targetAlert.Id);
            await LoadAlertsAsync();
            StatusMessage = $"Alerta silenciado para esta pasta por 30 dias.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Erro ao silenciar: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task AcknowledgeAlertAsync(DiskAlert? alert)
    {
        var targetAlert = alert ?? SelectedAlert;
        if (targetAlert == null) return;

        try
        {
            await AppServices.Database.AcknowledgeAlertAsync(targetAlert.Id);
            await LoadAlertsAsync();
            StatusMessage = "Alerta arquivado.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Erro ao arquivar alerta: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task LoadRulesAsync()
    {
        try
        {
            var rules = await AppServices.Database.GetWatchRulesAsync();
            WatchRules.Clear();
            foreach (var r in rules)
            {
                WatchRules.Add(r);
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Erro ao carregar regras: {ex.Message}";
        }
    }

    [RelayCommand]
    public async Task ToggleRuleAsync(WatchRule? rule)
    {
        if (rule == null) return;
        var updated = rule with { IsEnabled = !rule.IsEnabled };
        await AppServices.Database.UpsertWatchRuleAsync(updated);
        await LoadRulesAsync();
    }

    [RelayCommand]
    public void OpenNewRuleDialog()
    {
        EditorRuleId = Guid.NewGuid().ToString("N");
        EditorRuleName = "Vigiar Pasta Personalizada";
        EditorFolderPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        EditorMaxAgeDays = 30;
        EditorMinFileMb = 50;
        EditorExtensions = "";
        EditorFolderMaxMb = null;
        IsRuleEditorOpen = true;
    }

    [RelayCommand]
    public void OpenEditRuleDialog(WatchRule? rule)
    {
        if (rule == null) return;
        EditorRuleId = rule.Id;
        EditorRuleName = rule.Name;
        EditorFolderPath = rule.FolderPath;
        EditorMaxAgeDays = rule.MaxAgeDays;
        EditorMinFileMb = (int)(rule.MinFileSizeBytes / (1024 * 1024));
        EditorExtensions = string.Join(", ", rule.ExtensionFilters ?? Array.Empty<string>());
        EditorFolderMaxMb = rule.FolderMaxTotalBytes.HasValue ? (int)(rule.FolderMaxTotalBytes.Value / (1024 * 1024)) : null;
        IsRuleEditorOpen = true;
    }

    [RelayCommand]
    public async Task SaveRuleAsync()
    {
        if (string.IsNullOrWhiteSpace(EditorRuleName) || string.IsNullOrWhiteSpace(EditorFolderPath))
        {
            MessageBox.Show("Preencha o nome e a pasta da regra.", "Regra de Vigia", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string[] extensions = EditorExtensions
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim().StartsWith('.') ? x.Trim() : "." + x.Trim())
            .ToArray();

        long minBytes = (long)EditorMinFileMb * 1024 * 1024;
        long? maxFolderBytes = EditorFolderMaxMb.HasValue ? (long)EditorFolderMaxMb.Value * 1024 * 1024 : null;

        var rule = new WatchRule(
            EditorRuleId,
            EditorRuleName,
            EditorFolderPath,
            EditorMaxAgeDays,
            minBytes,
            extensions,
            maxFolderBytes,
            IsEnabled: true,
            IsBuiltIn: false);

        await AppServices.Database.UpsertWatchRuleAsync(rule);
        IsRuleEditorOpen = false;
        await LoadRulesAsync();
        StatusMessage = "Regra de vigia salva com sucesso!";
    }

    [RelayCommand]
    public void CancelEditRule()
    {
        IsRuleEditorOpen = false;
    }

    [RelayCommand]
    public async Task DeleteRuleAsync(WatchRule? rule)
    {
        if (rule == null) return;
        if (rule.IsBuiltIn)
        {
            MessageBox.Show("Regras padrão do sistema não podem ser excluídas, apenas desativadas.", "Aviso", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await AppServices.Database.DeleteWatchRuleAsync(rule.Id);
        await LoadRulesAsync();
        StatusMessage = "Regra excluída.";
    }

    [RelayCommand]
    public async Task LoadHistoryAndGrowthAsync(string? driveLetter)
    {
        string letter = driveLetter ?? "C:";
        try
        {
            var history = await AppServices.Database.GetDriveHistoryAsync(letter);
            HistoryRecords.Clear();
            foreach (var h in history)
            {
                HistoryRecords.Add(h);
            }

            var growth = await AppServices.Database.GetRecentGrowthAsync(letter);
            GrowthDeltas.Clear();
            foreach (var g in growth)
            {
                GrowthDeltas.Add(g);
            }
        }
        catch
        {
            // Histórico vazio inicialmente
        }
    }

    [RelayCommand]
    public void TestToast()
    {
        try
        {
            AppServices.Notifications.ShowInfoNotification(
                "Lookin - Monitoramento Ativo",
                "As notificações Toast nativas do Windows 11 estão funcionando perfeitamente!");
            StatusMessage = "Notificação de teste disparada.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Falha ao disparar Toast: {ex.Message}";
        }
    }
}
