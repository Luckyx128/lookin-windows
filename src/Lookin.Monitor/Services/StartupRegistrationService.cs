using Microsoft.Win32;

namespace Lookin.Monitor.Services;

public static class StartupRegistrationService
{
    private const string RunRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Lookin";

    public static bool IsRegistered()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistrySubKey, writable: false);
            if (key == null)
                return false;

            object? value = key.GetValue(ValueName);
            return value is string str && !string.IsNullOrWhiteSpace(str);
        }
        catch
        {
            return false;
        }
    }

    public static void SetRegistered(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunRegistrySubKey, writable: true);
            if (key == null)
                return;

            if (enabled)
            {
                string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Lookin.App.exe");
                string command = $"\"{exePath}\" --minimized";
                key.SetValue(ValueName, command, RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Suppress registry access errors in restricted or test environments
        }
    }
}
