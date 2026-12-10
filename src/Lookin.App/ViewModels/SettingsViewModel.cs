using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lookin.App.Services;
using Lookin.Core.Models;
using Lookin.Monitor.Contracts;
using Lookin.Monitor.Services;

namespace Lookin.App.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    [ObservableProperty]
    private bool _startWithWindows;

    [ObservableProperty]
    private bool _minimizeToTrayOnClose = true;

    [ObservableProperty]
    private bool _enableToastNotifications = true;

    [ObservableProperty]
    private bool _defaultDeleteToRecycleBin = true;

    [ObservableProperty]
    private int _diskCheckIntervalMinutes = 5;

    [ObservableProperty]
    private int _folderWatchIntervalMinutes = 30;

    [ObservableProperty]
    private long _totalFreedSpaceBytes;

    [ObservableProperty]
    private string _formattedTotalFreedSpace = "0 B";

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private string _selectedAccentHex = ThemeService.AccentHex;

    public IReadOnlyList<AccentOption> AccentOptions => ThemeService.AccentOptions;

    /// <summary>Troca a cor de destaque na hora e já persiste (não depende de "Salvar Alterações").</summary>
    [RelayCommand]
    public async Task SelectAccentAsync(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return;

        ThemeService.ApplyAccent(hex);
        SelectedAccentHex = ThemeService.AccentHex;

        try
        {
            var current = await AppServices.Database.GetSettingsAsync();
            await AppServices.Database.SaveSettingsAsync(current with { AccentColorHex = SelectedAccentHex });
        }
        catch (Exception ex)
        {
            StatusMessage = $"Falha ao salvar a cor de destaque: {ex.Message}";
        }
    }

    public string HybridArchitectureNotes { get; } =
        "O Lookin utiliza um mecanismo de análise híbrida projetado especificamente para o Windows 11:\n\n" +
        "1. Modo Rápido Universal (sem UAC):\n" +
        "   - Varredura multi-thread com FindFirstFileExW (FindExInfoBasic + FIND_FIRST_EX_LARGE_FETCH).\n" +
        "   - OneDrive Cloud-Only: arquivos em nuvem (RECALL_ON_DATA_ACCESS / OFFLINE) ocupam 0 B em disco e mantêm seu tamanho lógico intacto.\n" +
        "   - Compressão NTFS / CompactOS / Sparse: tamanho físico real alocado aferido via GetCompressedFileSizeW.\n" +
        "   - Deduplicação de Hardlinks (WinSxS): contabiliza o tamanho do arquivo apenas uma vez por FileId.\n" +
        "   - Reparse Points: junctions e symlinks são ignorados para prevenir loops recursivos e contagem duplicada.\n\n" +
        "2. Modo Turbo NTFS $MFT (com UAC sob demanda):\n" +
        "   - Processo auxiliar isolado (Lookin.MftHelper.exe) elevado via UAC.\n" +
        "   - Leitura direta da Master File Table ($MFT) e decodificação dos registros em 1 a 3 segundos.\n" +
        "   - Mapeia armazenamento de cópias de sombra VSS (Win32_ShadowStorage).\n\n" +
        "3. Gap Protegido do Sistema:\n" +
        "   - O Lookin calcula e expõe a diferença exata entre o espaço total usado pelo volume e os arquivos catalogados, " +
        "revelando espaço consumido por Restauração do Sistema, $LogFile e pastas bloqueadas.";

    public SettingsViewModel()
    {
    }

    public async Task InitializeAsync()
    {
        try
        {
            StartWithWindows = StartupRegistrationService.IsRegistered();
            var settings = await AppServices.Database.GetSettingsAsync();

            MinimizeToTrayOnClose = settings.MinimizeToTrayOnClose;
            AppServices.Tray.MinimizeToTrayOnClose = settings.MinimizeToTrayOnClose;

            EnableToastNotifications = settings.EnableToastNotifications;
            DefaultDeleteToRecycleBin = settings.DefaultDeleteToRecycleBin;
            DiskCheckIntervalMinutes = settings.DiskCheckIntervalMinutes;
            FolderWatchIntervalMinutes = settings.FolderWatchIntervalMinutes;
            SelectedAccentHex = ThemeService.AccentHex;

            TotalFreedSpaceBytes = await AppServices.Database.GetTotalFreedSpaceAsync();
            FormattedTotalFreedSpace = ByteFormatter.Format(TotalFreedSpaceBytes);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Erro ao carregar configurações: {ex.Message}";
        }
    }

    partial void OnStartWithWindowsChanged(bool value)
    {
        try
        {
            StartupRegistrationService.SetRegistered(value);
            StatusMessage = value ? "Inicialização com o Windows ativada." : "Inicialização com o Windows desativada.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Erro ao configurar inicialização: {ex.Message}";
        }
    }

    partial void OnMinimizeToTrayOnCloseChanged(bool value)
    {
        AppServices.Tray.MinimizeToTrayOnClose = value;
    }

    [RelayCommand]
    public async Task SaveSettingsAsync()
    {
        try
        {
            var current = await AppServices.Database.GetSettingsAsync();
            var settings = current with
            {
                StartWithWindows = StartWithWindows,
                MinimizeToTrayOnClose = MinimizeToTrayOnClose,
                EnableToastNotifications = EnableToastNotifications,
                DiskCheckIntervalMinutes = DiskCheckIntervalMinutes,
                FolderWatchIntervalMinutes = FolderWatchIntervalMinutes,
                DefaultDeleteToRecycleBin = DefaultDeleteToRecycleBin,
                AccentColorHex = SelectedAccentHex
            };

            await AppServices.Database.SaveSettingsAsync(settings);
            StatusMessage = "Configurações salvas com sucesso!";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Falha ao salvar configurações: {ex.Message}";
        }
    }
}
