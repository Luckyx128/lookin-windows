using System.Drawing;
using System.IO;
using System.Windows;
using System.Windows.Forms;
using Lookin.Core.Models;
using Lookin.Monitor.Contracts;
using Lookin.Monitor.Services;

namespace Lookin.App.Services;

public sealed class TrayService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _contextMenu;
    private readonly ToolStripMenuItem _openItem;
    private readonly ToolStripMenuItem _scanNowItem;
    private readonly ToolStripMenuItem _alertsItem;
    private readonly ToolStripMenuItem _exitItem;

    private Window? _mainWindow;
    private bool _isDisposed;
    private bool _isExplicitExit;
    private bool _hasShownMinimizeNotice;

    public bool MinimizeToTrayOnClose { get; set; } = true;

    public event Action? OpenRequested;
    public event Action? ScanNowRequested;
    public event Action? AlertsRequested;
    public event Action? ExitRequested;

    public TrayService()
    {
        _contextMenu = new ContextMenuStrip();

        _openItem = new ToolStripMenuItem("Abrir Lookin", null, (_, _) => OnOpen());
        _openItem.Font = new System.Drawing.Font(_openItem.Font, System.Drawing.FontStyle.Bold);

        _scanNowItem = new ToolStripMenuItem("Varrer Discos Agora", null, (_, _) => ScanNowRequested?.Invoke());
        _alertsItem = new ToolStripMenuItem("Alertas Pendentes", null, (_, _) => OnAlerts());
        _exitItem = new ToolStripMenuItem("Sair do Lookin", null, (_, _) => OnExit());

        _contextMenu.Items.Add(_openItem);
        _contextMenu.Items.Add(new ToolStripSeparator());
        _contextMenu.Items.Add(_scanNowItem);
        _contextMenu.Items.Add(_alertsItem);
        _contextMenu.Items.Add(new ToolStripSeparator());
        _contextMenu.Items.Add(_exitItem);

        _notifyIcon = new NotifyIcon
        {
            Text = "Lookin - Analisador de Disco",
            ContextMenuStrip = _contextMenu,
            Visible = true
        };

        LoadAppIcon();

        _notifyIcon.DoubleClick += (_, _) => OnOpen();
    }

    public void ConnectNotificationService(INotificationService? notificationService)
    {
        if (notificationService is WindowsToastNotificationService toastService)
        {
            toastService.FallbackBalloonRequested += (s, args) =>
            {
                var dispatcher = System.Windows.Application.Current?.Dispatcher;
                if (dispatcher != null && !dispatcher.CheckAccess())
                {
                    dispatcher.BeginInvoke(() => ShowBalloon(args.Title, args.Message, args.Severity));
                }
                else
                {
                    ShowBalloon(args.Title, args.Message, args.Severity);
                }
            };
        }
    }

    public void AttachMainWindow(Window window)
    {
        _mainWindow = window;
        _mainWindow.Closing += OnMainWindowClosing;
    }

    private void OnMainWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_isExplicitExit)
            return;

        if (MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            _mainWindow?.Hide();

            if (!_hasShownMinimizeNotice)
            {
                _hasShownMinimizeNotice = true;
                ShowBalloon(
                    "Lookin Minimizado",
                    "O Lookin continuará monitorando seus discos em segundo plano.",
                    AlertSeverity.Info);
            }
        }
    }

    public void UpdateStatus(IReadOnlyList<DriveOverview>? drives, int alertCount)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => UpdateStatusInternal(drives, alertCount));
            return;
        }

        UpdateStatusInternal(drives, alertCount);
    }

    private void UpdateStatusInternal(IReadOnlyList<DriveOverview>? drives, int alertCount)
    {
        try
        {
            string summary;
            if (drives != null && drives.Count > 0)
            {
                var driveParts = new List<string>();
                foreach (var d in drives.Take(2))
                {
                    string letter = d.DriveLetter.TrimEnd('\\', ':');
                    string free = ByteFormatter.Format(d.FreeBytes);
                    driveParts.Add($"{letter}: {free}");
                }
                string driveStr = string.Join(" | ", driveParts);
                summary = $"Lookin | {driveStr}";
                if (alertCount > 0)
                    summary += $" | {alertCount} alerta(s)";
            }
            else
            {
                summary = alertCount > 0 ? $"Lookin | {alertCount} alerta(s)" : "Lookin - Sistema OK";
            }

            // O limite seguro para NotifyIcon.Text no Windows é de 63 caracteres
            if (summary.Length > 63)
                summary = summary[..60] + "...";

            _notifyIcon.Text = summary;

            _alertsItem.Text = alertCount > 0 ? $"Alertas Pendentes ({alertCount})" : "Nenhum Alerta Pendente";
        }
        catch
        {
            // Ignora falhas se a aplicação estiver em processo de finalização
        }
    }

    public void ShowBalloon(string title, string message, AlertSeverity severity)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() => ShowBalloon(title, message, severity));
            return;
        }

        ToolTipIcon icon = severity switch
        {
            AlertSeverity.Critical => ToolTipIcon.Error,
            AlertSeverity.Warning => ToolTipIcon.Warning,
            _ => ToolTipIcon.Info
        };

        try
        {
            _notifyIcon.ShowBalloonTip(4000, title, message, icon);
        }
        catch
        {
            // Fallback silencioso
        }
    }

    private void OnOpen()
    {
        if (_mainWindow != null)
        {
            _mainWindow.Show();
            if (_mainWindow.WindowState == WindowState.Minimized)
                _mainWindow.WindowState = WindowState.Normal;
            _mainWindow.Activate();
            _mainWindow.Focus();
        }
        OpenRequested?.Invoke();
    }

    private void OnAlerts()
    {
        OnOpen();
        AlertsRequested?.Invoke();
    }

    private void OnExit()
    {
        _isExplicitExit = true;
        ExitRequested?.Invoke();
        Dispose();
        System.Windows.Application.Current?.Shutdown();
    }

    private void LoadAppIcon()
    {
        try
        {
            string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "lookin.ico");
            if (File.Exists(iconPath))
            {
                _notifyIcon.Icon = new Icon(iconPath);
                return;
            }

            var streamResource = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/lookin.ico"));
            if (streamResource?.Stream != null)
            {
                _notifyIcon.Icon = new Icon(streamResource.Stream);
                return;
            }
        }
        catch
        {
            // Fallback para ícone padrão do sistema
        }

        _notifyIcon.Icon = SystemIcons.Application;
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        _notifyIcon.Visible = false;
        try
        {
            _notifyIcon.Icon?.Dispose();
        }
        catch { }
        _notifyIcon.Dispose();
        _contextMenu.Dispose();
    }
}
