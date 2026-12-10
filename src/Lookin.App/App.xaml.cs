using System.Threading;
using System.Windows;
using Lookin.App.Services;

namespace Lookin.App;

public partial class App : System.Windows.Application
{
    private const string MutexName = "Global\\Lookin_SingleInstance_Mutex_App";
    private const string EventName = "Global\\Lookin_ShowMainWindow_Event_App";

    private Mutex? _mutex;
    private EventWaitHandle? _eventWaitHandle;
    private CancellationTokenSource? _eventWaitCts;
    private MainWindow? _mainWindow;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 0. Handlers Globais para Diagnóstico e Proteção contra Crash
        DispatcherUnhandledException += (s, args) =>
        {
            LogCrash("DispatcherUnhandledException", args.Exception);
            System.Windows.MessageBox.Show(
                $"Ocorreu um erro na interface do Lookin:\n\n{args.Exception.Message}\n\nDetalhes gravados em %LOCALAPPDATA%\\Lookin\\crash.log",
                "Lookin - Falha na Interface",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (s, args) =>
        {
            var ex = args.ExceptionObject as Exception;
            LogCrash("AppDomain.UnhandledException", ex);
            if (!args.IsTerminating)
            {
                System.Windows.MessageBox.Show(
                    $"Erro inesperado:\n\n{ex?.Message}\n\nDetalhes gravados em %LOCALAPPDATA%\\Lookin\\crash.log",
                    "Lookin - Erro Fatal",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        };

        TaskScheduler.UnobservedTaskException += (s, args) =>
        {
            LogCrash("TaskScheduler.UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        // 1. Verificação Single-Instance via Mutex e EventWaitHandle
        bool createdNew;
        try
        {
            _mutex = new Mutex(true, MutexName, out createdNew);
            _eventWaitHandle = new EventWaitHandle(false, EventResetMode.AutoReset, EventName);
        }
        catch
        {
            createdNew = true;
        }

        if (!createdNew)
        {
            // Instância existente já em execução: sinaliza para restaurar e encerra
            try
            {
                _eventWaitHandle?.Set();
            }
            catch { }

            Shutdown();
            return;
        }

        // 2. Iniciar thread de escuta do EventWaitHandle para restaurar janela se nova instância for disparada
        StartEventListener();

        // 3. Inicializar Composition Root / Injeção de Dependências
        await AppServices.InitializeAsync();

        // 3.1 Tema monocromático: aplica a cor de destaque salva antes de criar a janela
        try
        {
            var settings = await AppServices.Database.GetSettingsAsync();
            ThemeService.ApplyAccent(settings.AccentColorHex);
        }
        catch (Exception ex)
        {
            LogCrash("ThemeService.ApplyAccent", ex);
            ThemeService.ApplyAccent(ThemeService.DefaultAccentHex);
        }

        // 4. Criar MainWindow
        _mainWindow = new MainWindow();

        // Anexar Tray à janela
        AppServices.Tray.AttachMainWindow(_mainWindow);

        // Conectar eventos do Tray aos comandos da janela
        AppServices.Tray.OpenRequested += () =>
        {
            Dispatcher.Invoke(() =>
            {
                _mainWindow.Show();
                if (_mainWindow.WindowState == WindowState.Minimized)
                    _mainWindow.WindowState = WindowState.Normal;
                _mainWindow.Activate();
                _mainWindow.Focus();
            });
        };

        AppServices.Tray.ScanNowRequested += () =>
        {
            _ = Dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    _mainWindow.Show();
                    _mainWindow.Activate();
                    _mainWindow.ViewModel.NavigateTo("Dashboard");
                    await _mainWindow.ViewModel.DashboardVM.ScanNowAsync();
                }
                catch (Exception ex)
                {
                    LogCrash("Tray.ScanNowRequested", ex);
                }
            });
        };

        AppServices.Tray.AlertsRequested += () =>
        {
            Dispatcher.Invoke(() =>
            {
                _mainWindow.Show();
                _mainWindow.Activate();
                _mainWindow.ViewModel.NavigateTo("Monitor");
            });
        };

        // 5. Suporte a argumento --minimized (iniciar direto na bandeja)
        bool startMinimized = e.Args.Any(arg => string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase));

        if (!startMinimized)
        {
            _mainWindow.Show();
        }

        // 6. Inicializar ViewModel imediatamente após exibir a janela (ou em background se --minimized)
        try
        {
            await _mainWindow.ViewModel.InitializeAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Erro ao inicializar ViewModel: {ex.Message}");
        }
    }

    private void StartEventListener()
    {
        _eventWaitCts = new CancellationTokenSource();
        var token = _eventWaitCts.Token;

        var thread = new Thread(() =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (_eventWaitHandle?.WaitOne() == true)
                    {
                        Dispatcher.Invoke(() =>
                        {
                            if (_mainWindow != null)
                            {
                                _mainWindow.Show();
                                if (_mainWindow.WindowState == WindowState.Minimized)
                                    _mainWindow.WindowState = WindowState.Normal;
                                _mainWindow.Activate();
                                _mainWindow.Focus();
                            }
                        });
                    }
                }
                catch
                {
                    break;
                }
            }
        })
        {
            IsBackground = true,
            Name = "Lookin_SingleInstance_Listener"
        };

        thread.Start();
    }

    private static void LogCrash(string source, Exception? ex)
    {
        try
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var logDir = System.IO.Path.Combine(localAppData, "Lookin");
            System.IO.Directory.CreateDirectory(logDir);
            var logFile = System.IO.Path.Combine(logDir, "crash.log");

            var message = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{source}] {ex?.GetType().FullName}: {ex?.Message}\n{ex?.StackTrace}\nInnerException: {ex?.InnerException?.Message}\n{new string('-', 80)}\n";
            System.IO.File.AppendAllText(logFile, message);
        }
        catch
        {
            // Fallback caso I/O falhe
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _eventWaitCts?.Cancel();
        _eventWaitHandle?.Dispose();

        if (_mutex != null)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch { }
            _mutex.Dispose();
        }

        try
        {
            AppServices.BackgroundMonitor?.Stop();
            AppServices.BackgroundMonitor?.Dispose();
            AppServices.Tray?.Dispose();
            (AppServices.Database as IDisposable)?.Dispose();
        }
        catch { }

        base.OnExit(e);
    }
}
