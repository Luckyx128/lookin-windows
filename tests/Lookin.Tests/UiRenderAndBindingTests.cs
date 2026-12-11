using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows.Threading;
using Lookin.App;
using Lookin.App.ViewModels;
using Lookin.App.Views;
using Lookin.Cleanup.Contracts;
using Lookin.Core.Models;
using Lookin.Monitor.Contracts;
using Xunit;

// Aliases explícitos conforme exigido pelo prompt para prevenir ambiguidade com WinForms/System.Drawing
using WpfSize = System.Windows.Size;
using WpfRect = System.Windows.Rect;
using WpfApplication = System.Windows.Application;
using WpfWindow = System.Windows.Window;
using WpfVisibility = System.Windows.Visibility;

namespace Lookin.Tests;

/// <summary>
/// Listener de diagnóstico que intercepta eventos do PresentationTraceSources.DataBindingSource
/// e falha imediatamente caso ocorram erros de binding WPF (especialmente TwoWay em propriedades readonly).
/// </summary>
public sealed class BindingErrorTraceListener : TraceListener
{
    public List<string> CapturedErrors { get; } = new();

    public override void Write(string? message)
    {
        Record(message);
    }

    public override void WriteLine(string? message)
    {
        Record(message);
    }

    public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? message)
    {
        if (eventType == TraceEventType.Error || eventType == TraceEventType.Critical)
        {
            Record($"[{eventType}] {message}");
        }
    }

    public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? format, params object?[]? args)
    {
        if (eventType == TraceEventType.Error || eventType == TraceEventType.Critical)
        {
            var msg = (args != null && args.Length > 0 && format != null) ? string.Format(format, args) : format;
            Record($"[{eventType}] {msg}");
        }
    }

    private void Record(string? msg)
    {
        if (!string.IsNullOrWhiteSpace(msg))
        {
            CapturedErrors.Add(msg);
        }
    }

    public void AssertNoCriticalErrors()
    {
        // Falha caso ocorra QUALQUER erro crítico de DataBinding WPF (TwoWay em readonly, tipo incompatível, Lookin.*)
        var criticalErrors = CapturedErrors
            .Where(m => m.Contains("TwoWay", StringComparison.OrdinalIgnoreCase) ||
                        m.Contains("Lookin.", StringComparison.OrdinalIgnoreCase) ||
                        m.Contains("UsedPercentage", StringComparison.OrdinalIgnoreCase) ||
                        m.Contains("OneWayToSource", StringComparison.OrdinalIgnoreCase) ||
                        m.Contains("BindingExpression", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (criticalErrors.Count > 0)
        {
            throw new InvalidOperationException(
                $"Erros críticos de WPF DataBinding detectados ({criticalErrors.Count} erro(s)):\n" +
                string.Join("\n", criticalErrors));
        }
    }
}

/// <summary>
/// Helper de execução em thread STA dedicada que reutiliza uma única instância de Lookin.App.App
/// inicializada via InitializeComponent() (sem disparar OnStartup).
/// </summary>
public static class WpfStaTestRunner
{
    private static readonly object s_staLock = new();
    private static Thread? s_staThread;
    private static Dispatcher? s_staDispatcher;
    private static readonly TaskCompletionSource<bool> s_dispatcherReady = new();

    /// <summary>Exceções assíncronas do Dispatcher tratadas pelo runner (ver EnsureStaThreadInitialized).</summary>
    public static System.Collections.Concurrent.ConcurrentBag<Exception> AsyncDispatcherExceptions { get; } = new();

    private static void EnsureStaThreadInitialized()
    {
        lock (s_staLock)
        {
            if (s_staThread == null)
            {
                s_staThread = new Thread(() =>
                {
                    try
                    {
                        if (WpfApplication.Current == null)
                        {
                            // Não usar Lookin.App.App: o construtor de Application enfileira OnStartup no
                            // Dispatcher, e o Dispatcher.Run() abaixo o executaria de verdade (mutex de instância
                            // única, serviços, bandeja, MainWindow). Com o Lookin aberto, o mutex já existe e
                            // OnStartup chama Shutdown(), derrubando todos os testes de UI seguintes.
                            // Uma Application simples com os mesmos recursos de App.xaml evita isso.
                            var app = new WpfApplication { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
                            var resources = new System.Windows.ResourceDictionary();
                            resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ThemesDictionary { Theme = Wpf.Ui.Appearance.ApplicationTheme.Dark });
                            resources.MergedDictionaries.Add(new Wpf.Ui.Markup.ControlsDictionary());
                            resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                            {
                                Source = new Uri("pack://application:,,,/Lookin.App;component/Themes/LookinPalette.xaml", UriKind.Absolute)
                            });
                            resources["FlexVis"] = new Lookin.App.Converters.FlexibleVisibilityConverter();
                            app.Resources = resources;
                        }
                        s_staDispatcher = Dispatcher.CurrentDispatcher;
                        // Sem Application.Run(), callbacks assíncronos internos da WPF-UI disparam exceções
                        // que só existem no ambiente de teste (ContextMenuLoader com URI pack:// não registrada,
                        // animação de SymbolIcon com recurso diferido nulo). Sem tratá-las, o Dispatcher encerra
                        // a Application compartilhada e todos os testes seguintes falham com
                        // "O objeto de aplicativo está sendo desligado". Elas ficam registradas para diagnóstico.
                        s_staDispatcher.UnhandledException += (_, e) =>
                        {
                            AsyncDispatcherExceptions.Add(e.Exception);
                            System.Diagnostics.Trace.WriteLine($"[WpfStaTestRunner] Exceção assíncrona no Dispatcher: {e.Exception.GetType().Name}: {e.Exception.Message}");
                            e.Handled = true;
                        };
                        s_dispatcherReady.SetResult(true);
                        Dispatcher.Run();
                    }
                    catch (Exception ex)
                    {
                        s_dispatcherReady.TrySetException(ex);
                    }
                })
                {
                    IsBackground = true,
                    Name = "Lookin_Wpf_STA_Worker"
                };
                s_staThread.SetApartmentState(ApartmentState.STA);
                s_staThread.Start();
                s_dispatcherReady.Task.GetAwaiter().GetResult();
            }
        }
    }

    public static void Run(Action action)
    {
        EnsureStaThreadInitialized();
        Exception? caught = null;
        s_staDispatcher!.Invoke(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        });

        if (caught != null)
        {
            ExceptionDispatchInfo.Capture(caught).Throw();
        }
    }

    public static void MeasureAndArrange(System.Windows.UIElement element, double width = 1360, double height = 860)
    {
        var size = new WpfSize(width, height);
        var rect = new WpfRect(0, 0, width, height);

        element.Measure(size);
        element.Arrange(rect);
        element.UpdateLayout();
    }
}

public class UiRenderAndBindingTests
{
    private static void ExecuteWithBindingDiagnostics(Action action)
    {
        var listener = new BindingErrorTraceListener();
        var traceSource = PresentationTraceSources.DataBindingSource;
        var originalLevel = traceSource.Switch.Level;

        traceSource.Listeners.Add(listener);
        traceSource.Switch.Level = SourceLevels.Error;

        try
        {
            action();
            listener.AssertNoCriticalErrors();
        }
        finally
        {
            traceSource.Listeners.Remove(listener);
            traceSource.Switch.Level = originalLevel;
        }
    }

    #region A. MainWindow & Navegação Completa

    [Fact]
    public void MainWindow_WithNavigationAndAlertBadge_RendersWithoutErrors()
    {
        WpfStaTestRunner.Run(() =>
        {
            ExecuteWithBindingDiagnostics(() =>
            {
                var window = new MainWindow();
                var vm = window.ViewModel;
                vm.UnreadAlertsCount = 3;

                string[] pages = ["Dashboard", "Explorer", "Monitor", "Cleanup", "Settings"];

                foreach (var page in pages)
                {
                    vm.NavigateTo(page);
                    Assert.Equal(page, vm.CurrentPageTag);
                    Assert.NotNull(vm.CurrentPageViewModel);

                    WpfStaTestRunner.MeasureAndArrange(window, 1360, 860);
                }

                Assert.Equal(3, vm.UnreadAlertsCount);
            });
        });
    }

    #endregion

    #region B. DashboardPage (Regressão de UsedPercentage, IsScanIndeterminate, CategoryBreakdown)

    [Fact]
    public void DashboardPage_WithRealDrivesAndScanningProgress_RendersWithoutUsedPercentageCrash()
    {
        WpfStaTestRunner.Run(() =>
        {
            ExecuteWithBindingDiagnostics(() =>
            {
                var page = new DashboardPage();
                var vm = new DashboardViewModel();
                page.DataContext = vm;

                // 1. Populado com 2 DriveOverview reais em Drives e SelectedDrive (testando UsedPercentage readonly!)
                var driveC = new DriveOverview(
                    "C:", @"C:\", "Windows", "NTFS", DriveType.Fixed,
                    500L * 1024 * 1024 * 1024,
                    200L * 1024 * 1024 * 1024,
                    300L * 1024 * 1024 * 1024,
                    true, true, "SSD NVMe", "Samsung 980 Pro");

                var driveD = new DriveOverview(
                    "D:", @"D:\", "Dados", "NTFS", DriveType.Fixed,
                    1000L * 1024 * 1024 * 1024,
                    600L * 1024 * 1024 * 1024,
                    400L * 1024 * 1024 * 1024,
                    true, true, "HDD", "Seagate Barracuda");

                vm.Drives.Add(driveC);
                vm.Drives.Add(driveD);
                vm.SelectedDrive = driveC;

                // 2. IsScanning = true com ScanPercent = null (testando IsScanIndeterminate e ProgressBar)
                vm.IsScanning = true;
                vm.ScanPercent = null;
                Assert.True(vm.IsScanIndeterminate);
                WpfStaTestRunner.MeasureAndArrange(page, 1360, 860);

                // ScanPercent = 42.5 (determinate)
                vm.ScanPercent = 42.5;
                Assert.False(vm.IsScanIndeterminate);
                WpfStaTestRunner.MeasureAndArrange(page, 1360, 860);

                // 3. CategoryBreakdown populado com CategorySummary (Mode=OneWay para SizeOnDisk)
                vm.CategoryBreakdown.Add(new CategorySummary(FileCategory.AppsAndGames, "Aplicativos e Jogos", "#38BDF8", 120L * 1024 * 1024 * 1024, 115L * 1024 * 1024 * 1024, 45000));
                vm.CategoryBreakdown.Add(new CategorySummary(FileCategory.Videos, "Vídeos", "#F59E0B", 80L * 1024 * 1024 * 1024, 80L * 1024 * 1024 * 1024, 120));
                vm.CategoryBreakdown.Add(new CategorySummary(FileCategory.DevAndCaches, "Desenvolvimento e Caches", "#EC4899", 50L * 1024 * 1024 * 1024, 48L * 1024 * 1024 * 1024, 150000));
                vm.HasCategoryBreakdown = true;

                // 4. TopFolders
                vm.TopFolders.Add(new FolderSummary(1, @"C:\Program Files", "Program Files", 80L * 1024 * 1024 * 1024, 75L * 1024 * 1024 * 1024, 30000, 1200, DateTimeOffset.Now));
                vm.TopFolders.Add(new FolderSummary(2, @"C:\Users", "Users", 60L * 1024 * 1024 * 1024, 58L * 1024 * 1024 * 1024, 50000, 3000, DateTimeOffset.Now));

                // 5. TopFiles
                vm.TopFiles.Add(new ScanNodeDisplayItem
                {
                    NodeIndex = 10,
                    Name = "huge_virtual_disk.vhdx",
                    FullPath = @"C:\VMs\huge_virtual_disk.vhdx",
                    IsDirectory = false,
                    Category = FileCategory.BackupsAndVms,
                    CategoryName = "Máquinas Virtuais",
                    CategoryColorHex = "#8B5CF6",
                    SizeOnDisk = 45L * 1024 * 1024 * 1024,
                    LogicalSize = 45L * 1024 * 1024 * 1024,
                    FormattedSizeOnDisk = "41,91 GB",
                    FormattedLogicalSize = "41,91 GB",
                    Percentage = 15.0,
                    ModifiedDate = DateTimeOffset.Now,
                    IsCloud = false,
                    IsCompressed = false,
                    IsSparse = false,
                    IsProtected = false
                });

                // 6. ActiveAlerts
                var alert = new DiskAlert(
                    "alert-1",
                    AlertType.LowDiskSpace,
                    AlertSeverity.Warning,
                    "Atenção Necessária no Armazenamento",
                    "Existem pastas consumindo espaço excessivo que podem ser limpas.",
                    @"C:\",
                    50L * 1024 * 1024 * 1024,
                    DateTimeOffset.Now,
                    false,
                    new List<WatchMatchItem>
                    {
                        new WatchMatchItem(@"C:\Downloads\installer.iso", "installer.iso", 5L * 1024 * 1024 * 1024, DateTimeOffset.Now.AddDays(-40), DateTimeOffset.Now.AddDays(-50), 40)
                    });
                vm.ActiveAlerts.Add(alert);
                vm.HasActiveAlerts = true;

                // Força layout de todos os DataTemplates (WrapPanel dos discos, Categories, TopFolders, TopFiles)
                WpfStaTestRunner.MeasureAndArrange(page, 1360, 860);

                Assert.True(vm.HasActiveAlerts);
                Assert.True(vm.HasCategoryBreakdown);
                Assert.Equal(2, vm.Drives.Count);
            });
        });
    }

    #endregion

    #region C. ExplorerPage

    [Fact]
    public void ExplorerPage_WithDrivesChildrenAndBreadcrumbs_RendersWithoutErrors()
    {
        WpfStaTestRunner.Run(() =>
        {
            ExecuteWithBindingDiagnostics(() =>
            {
                var page = new ExplorerPage();
                var vm = new ExplorerViewModel();
                page.DataContext = vm;

                // Drives
                var drive = new DriveOverview("C:", @"C:\", "Windows", "NTFS", DriveType.Fixed, 500L * 1024 * 1024 * 1024, 200L * 1024 * 1024 * 1024, 300L * 1024 * 1024 * 1024, true, true);
                vm.Drives.Add(drive);
                vm.SelectedDrive = drive;

                // Breadcrumbs
                vm.Breadcrumbs.Add(new BreadcrumbItem { Name = "C:", NodeIndex = 0, FullPath = @"C:\" });
                vm.Breadcrumbs.Add(new BreadcrumbItem { Name = "Users", NodeIndex = 1, FullPath = @"C:\Users" });
                vm.Breadcrumbs.Add(new BreadcrumbItem { Name = "Lucas", NodeIndex = 2, FullPath = @"C:\Users\Lucas" });

                // CurrentChildren
                var item1 = new ScanNodeDisplayItem
                {
                    NodeIndex = 101,
                    Name = "Downloads",
                    FullPath = @"C:\Users\Lucas\Downloads",
                    IsDirectory = true,
                    Category = FileCategory.Other,
                    CategoryName = "Outros",
                    CategoryColorHex = "#64748B",
                    SizeOnDisk = 15L * 1024 * 1024 * 1024,
                    LogicalSize = 15L * 1024 * 1024 * 1024,
                    FormattedSizeOnDisk = "13,97 GB",
                    FormattedLogicalSize = "13,97 GB",
                    Percentage = 50.0,
                    ModifiedDate = DateTimeOffset.Now,
                    IsCloud = false,
                    IsCompressed = false,
                    IsSparse = false,
                    IsProtected = false
                };

                var item2 = new ScanNodeDisplayItem
                {
                    NodeIndex = 102,
                    Name = "documento_antigo.pdf",
                    FullPath = @"C:\Users\Lucas\documento_antigo.pdf",
                    IsDirectory = false,
                    Category = FileCategory.Documents,
                    CategoryName = "Documentos",
                    CategoryColorHex = "#10B981",
                    SizeOnDisk = 2L * 1024 * 1024,
                    LogicalSize = 2L * 1024 * 1024,
                    FormattedSizeOnDisk = "2,00 MB",
                    FormattedLogicalSize = "2,00 MB",
                    Percentage = 0.1,
                    ModifiedDate = DateTimeOffset.Now.AddDays(-120),
                    IsCloud = true,
                    IsCompressed = true,
                    IsSparse = false,
                    IsProtected = true
                };

                vm.CurrentChildren.Add(item1);
                vm.CurrentChildren.Add(item2);
                vm.SelectedItem = item1;

                WpfStaTestRunner.MeasureAndArrange(page, 1360, 860);

                Assert.Equal(2, vm.CurrentChildren.Count);
                Assert.Equal(3, vm.Breadcrumbs.Count);
                Assert.NotNull(vm.SelectedItem);
            });
        });
    }

    #endregion

    #region D. MonitorPage

    [Fact]
    public void MonitorPage_WithAlertsRulesAndGrowthDeltas_RendersWithoutErrors()
    {
        WpfStaTestRunner.Run(() =>
        {
            ExecuteWithBindingDiagnostics(() =>
            {
                var page = new MonitorPage();
                var vm = new MonitorViewModel();
                page.DataContext = vm;

                // Alertas
                var match1 = new WatchMatchItem(@"C:\Users\Lucas\Downloads\installer.iso", "installer.iso", 4L * 1024 * 1024 * 1024, DateTimeOffset.Now.AddDays(-45), DateTimeOffset.Now.AddDays(-50), 45);
                var alert = new DiskAlert(
                    "rule-alert-1",
                    AlertType.OldFilesInWatchedFolder,
                    AlertSeverity.Warning,
                    "Arquivos Antigos em Downloads",
                    "Foram localizados 1 arquivo(s) com mais de 30 dias em Downloads.",
                    @"C:\Users\Lucas\Downloads",
                    4L * 1024 * 1024 * 1024,
                    DateTimeOffset.Now,
                    false,
                    new List<WatchMatchItem> { match1 });
                vm.Alerts.Add(alert);
                vm.SelectedAlert = alert;

                // Regras de vigilância
                vm.WatchRules.Add(new WatchRule("rule-1", "Downloads > 30 dias", @"C:\Users\Lucas\Downloads", 30, 50L * 1024 * 1024, new[] { ".exe", ".iso", ".msi" }, null, true, true));
                vm.WatchRules.Add(new WatchRule("rule-2", "Vídeos Gravados > 60 dias", @"C:\Users\Lucas\Videos", 60, 200L * 1024 * 1024, new[] { ".mp4", ".mkv" }, null, true, false));

                // GrowthDeltas (Quem cresceu?)
                vm.GrowthDeltas.Add(new FolderGrowthDelta(@"C:\Users\Lucas\AppData\Local", 10L * 1024 * 1024 * 1024, 16L * 1024 * 1024 * 1024, 6L * 1024 * 1024 * 1024, DateTimeOffset.Now.AddDays(-7), DateTimeOffset.Now));
                vm.GrowthDeltas.Add(new FolderGrowthDelta(@"C:\Docker\volumes", 20L * 1024 * 1024 * 1024, 25L * 1024 * 1024 * 1024, 5L * 1024 * 1024 * 1024, DateTimeOffset.Now.AddDays(-7), DateTimeOffset.Now));

                WpfStaTestRunner.MeasureAndArrange(page, 1360, 860);

                Assert.Single(vm.Alerts);
                Assert.Equal(2, vm.WatchRules.Count);
                Assert.Equal(2, vm.GrowthDeltas.Count);
            });
        });
    }

    #endregion

    #region E. CleanupPage

    [Fact]
    public void CleanupPage_WithAllCandidateTypesAndTabs_RendersWithoutErrors()
    {
        WpfStaTestRunner.Run(() =>
        {
            ExecuteWithBindingDiagnostics(() =>
            {
                var page = new CleanupPage();
                var vm = new CleanupViewModel();
                page.DataContext = vm;

                // Tab 0: Space Hogs (Safe, Review, System)
                vm.SafeCandidates.Add(new SpaceHogCandidate(
                    "temp-win", "Arquivos Temporários do Windows", "Arquivos obsoletos em C:\\Windows\\Temp",
                    "Temporários", SpaceHogSafety.SafeToClean, 4_500_000_000L, 340, new[] { @"C:\Windows\Temp" }));

                vm.ReviewCandidates.Add(new SpaceHogCandidate(
                    "downloads-old", "Instaladores em Downloads", "Arquivos executáveis antigos em Downloads",
                    "Downloads", SpaceHogSafety.ReviewRecommended, 12_000_000_000L, 15, new[] { @"C:\Users\Lucas\Downloads" }));

                vm.SystemVmItems.Add(new SpaceHogCandidate(
                    "wsl-vhdx", "Disco Virtual WSL2 (ext4.vhdx)", "Instalação do Ubuntu ocupando espaço",
                    "Máquinas Virtuais", SpaceHogSafety.SystemManagedInfoOnly, 35_000_000_000L, 1, new[] { @"C:\WSL\ext4.vhdx" }, "wsl --shutdown; optimize-vhd"));

                // Tab 1: Large & Old Files
                vm.LargeFiles.Add(new ScanNodeDisplayItem
                {
                    NodeIndex = 201,
                    Name = "base_dados.bak",
                    FullPath = @"C:\Backups\base_dados.bak",
                    IsDirectory = false,
                    Category = FileCategory.BackupsAndVms,
                    CategoryName = "Backups",
                    CategoryColorHex = "#8B5CF6",
                    SizeOnDisk = 18L * 1024 * 1024 * 1024,
                    LogicalSize = 18L * 1024 * 1024 * 1024,
                    FormattedSizeOnDisk = "16,76 GB",
                    FormattedLogicalSize = "16,76 GB",
                    Percentage = 10.0,
                    ModifiedDate = DateTimeOffset.Now,
                    IsCloud = false,
                    IsCompressed = false,
                    IsSparse = false,
                    IsProtected = false
                });

                vm.OldFiles.Add(new ScanNodeDisplayItem
                {
                    NodeIndex = 202,
                    Name = "archive_2021.tar.gz",
                    FullPath = @"C:\OldArchives\archive_2021.tar.gz",
                    IsDirectory = false,
                    Category = FileCategory.Other,
                    CategoryName = "Outros",
                    CategoryColorHex = "#64748B",
                    SizeOnDisk = 8L * 1024 * 1024 * 1024,
                    LogicalSize = 8L * 1024 * 1024 * 1024,
                    FormattedSizeOnDisk = "7,45 GB",
                    FormattedLogicalSize = "7,45 GB",
                    Percentage = 5.0,
                    ModifiedDate = DateTimeOffset.Now.AddDays(-600),
                    IsCloud = false,
                    IsCompressed = false,
                    IsSparse = false,
                    IsProtected = false
                });

                // Tab 2: Duplicate Groups
                vm.DuplicateGroups.Add(new DuplicateGroupDisplayItem
                {
                    Hash = "ABC123DEF456",
                    FileSize = 2L * 1024 * 1024 * 1024,
                    FormattedSize = "1,86 GB",
                    WastedBytes = 2L * 1024 * 1024 * 1024,
                    FormattedWasted = "1,86 GB",
                    FilePaths = new List<string> { @"C:\backup\dataset.zip", @"D:\copies\dataset.zip" }
                });

                // Testa a renderização de todas as abas
                for (int tab = 0; tab < 4; tab++)
                {
                    vm.SelectedTabIndex = tab;
                    WpfStaTestRunner.MeasureAndArrange(page, 1360, 860);
                }

                Assert.Single(vm.SafeCandidates);
                Assert.Single(vm.ReviewCandidates);
                Assert.Single(vm.DuplicateGroups);
                Assert.Single(vm.SystemVmItems);
            });
        });
    }

    #endregion

    #region F. SettingsPage

    [Fact]
    public void SettingsPage_WithSettingsModel_RendersWithoutErrors()
    {
        WpfStaTestRunner.Run(() =>
        {
            ExecuteWithBindingDiagnostics(() =>
            {
                var page = new SettingsPage();
                var vm = new SettingsViewModel
                {
                    StartWithWindows = true,
                    MinimizeToTrayOnClose = true,
                    EnableToastNotifications = true,
                    DefaultDeleteToRecycleBin = true,
                    DiskCheckIntervalMinutes = 15,
                    FolderWatchIntervalMinutes = 45,
                    TotalFreedSpaceBytes = 150L * 1024 * 1024 * 1024,
                    FormattedTotalFreedSpace = "139,70 GB",
                    StatusMessage = "Todas as alterações gravadas com sucesso no banco de dados."
                };
                page.DataContext = vm;

                WpfStaTestRunner.MeasureAndArrange(page, 1360, 860);

                Assert.True(vm.StartWithWindows);
                Assert.Equal(15, vm.DiskCheckIntervalMinutes);
                Assert.Equal(45, vm.FolderWatchIntervalMinutes);
            });
        });
    }

    #endregion
}
