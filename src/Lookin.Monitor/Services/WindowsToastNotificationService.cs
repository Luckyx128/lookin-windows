using System.Security;
using Lookin.Monitor.Contracts;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Lookin.Monitor.Services;

public sealed class WindowsToastNotificationService : INotificationService
{
    public const string AppUserModelId = "Lookin.App";

    public event EventHandler<(string Title, string Message, AlertSeverity Severity)>? FallbackBalloonRequested;

    public WindowsToastNotificationService()
    {
    }

    public void Initialize()
    {
        try
        {
            RegisterAppUserModelId();
        }
        catch
        {
            // Non-fatal if registry write fails in restricted/test environments
        }
    }

    public static void RegisterAppUserModelId()
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + AppUserModelId);
        if (key != null)
        {
            key.SetValue("DisplayName", "Lookin");
            key.SetValue("ShowInSettings", 1, RegistryValueKind.DWord);

            string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Lookin.App.exe");
            key.SetValue("IconUri", exePath);
        }
    }

    public void ShowAlertNotification(DiskAlert alert)
    {
        try
        {
            SendToast(alert.Title, alert.Message);
        }
        catch
        {
            FallbackBalloonRequested?.Invoke(this, (alert.Title, alert.Message, alert.Severity));
        }
    }

    public void ShowInfoNotification(string title, string message)
    {
        try
        {
            SendToast(title, message);
        }
        catch
        {
            FallbackBalloonRequested?.Invoke(this, (title, message, AlertSeverity.Info));
        }
    }

    private static void SendToast(string title, string message)
    {
        string escapedTitle = SecurityElement.Escape(title) ?? string.Empty;
        string escapedMessage = SecurityElement.Escape(message) ?? string.Empty;

        string xml = $@"
<toast duration=""short"">
    <visual>
        <binding template=""ToastGeneric"">
            <text id=""1"">{escapedTitle}</text>
            <text id=""2"">{escapedMessage}</text>
        </binding>
    </visual>
</toast>";

        var xmlDoc = new XmlDocument();
        xmlDoc.LoadXml(xml);

        var toast = new ToastNotification(xmlDoc);
        var notifier = ToastNotificationManager.CreateToastNotifier(AppUserModelId);
        notifier.Show(toast);
    }
}
