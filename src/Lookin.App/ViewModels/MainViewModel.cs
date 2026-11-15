using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lookin.App.Services;

namespace Lookin.App.ViewModels;

public partial class MainViewModel : ObservableObject
{
    [ObservableProperty]
    private string _title = "Lookin";

    [ObservableProperty]
    private string _currentPageTag = "Dashboard";

    [ObservableProperty]
    private object? _currentPageViewModel;

    [ObservableProperty]
    private int _unreadAlertsCount;

    [ObservableProperty]
    private string _footerStatus = "Lookin pronto para monitorar seus discos.";

    public DashboardViewModel DashboardVM { get; } = new();
    public ExplorerViewModel ExplorerVM { get; } = new();
    public MonitorViewModel MonitorVM { get; } = new();
    public CleanupViewModel CleanupVM { get; } = new();
    public SettingsViewModel SettingsVM { get; } = new();

    public MainViewModel()
    {
        DashboardVM.RequestNavigate = (page, arg) => NavigateTo(page, arg);
        CurrentPageViewModel = DashboardVM;
    }

    public async Task InitializeAsync()
    {
        // 1. Carregar primeiro as views prioritárias e status imediato
        await DashboardVM.InitializeAsync();
        await ExplorerVM.InitializeAsync();
        await MonitorVM.InitializeAsync();
        await SettingsVM.InitializeAsync();

        UnreadAlertsCount = MonitorVM.Alerts.Count;
        AppServices.Tray.UpdateStatus(DashboardVM.Drives, UnreadAlertsCount);

        // Conectar eventos do BackgroundMonitor
        AppServices.BackgroundMonitor.AlertsUpdated += (s, alerts) =>
        {
            System.Windows.Application.Current?.Dispatcher.Invoke(async () =>
            {
                await DashboardVM.LoadAlertsAsync();
                await MonitorVM.LoadAlertsAsync();
                UnreadAlertsCount = alerts.Count;
                AppServices.Tray.UpdateStatus(DashboardVM.Drives, alerts.Count);
            });
        };

        AppServices.BackgroundMonitor.DrivesUpdated += (s, drives) =>
        {
            System.Windows.Application.Current?.Dispatcher.Invoke(async () =>
            {
                await DashboardVM.LoadDrivesAsync();
                await ExplorerVM.LoadDrivesAsync();
                AppServices.Tray.UpdateStatus(drives, UnreadAlertsCount);
            });
        };

        // 2. Disparar CleanupVM de forma assíncrona sem travar a exibição e os dados iniciais do Tray
        var cleanupTask = CleanupVM.InitializeAsync();
        await cleanupTask;
    }

    [RelayCommand]
    public void NavigateTo(string pageTag)
    {
        NavigateTo(pageTag, null);
    }

    public void NavigateTo(string pageTag, object? parameter)
    {
        CurrentPageTag = pageTag;

        switch (pageTag)
        {
            case "Dashboard":
                CurrentPageViewModel = DashboardVM;
                break;
            case "Explorer":
                if (parameter is int nodeIdx)
                {
                    ExplorerVM.NavigateToDirectory(nodeIdx);
                }
                else if (AppServices.LastScanResult != null && ExplorerVM.CurrentScanResult == null)
                {
                    ExplorerVM.SetScanResult(AppServices.LastScanResult);
                }
                CurrentPageViewModel = ExplorerVM;
                break;
            case "Monitor":
                CurrentPageViewModel = MonitorVM;
                break;
            case "Cleanup":
                CurrentPageViewModel = CleanupVM;
                break;
            case "Settings":
                CurrentPageViewModel = SettingsVM;
                break;
        }
    }
}
