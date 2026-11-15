using System.Collections.Concurrent;
using Lookin.App.Services;
using Lookin.Cleanup.Contracts;
using Lookin.Cleanup.Services;
using Lookin.Core.Interfaces;
using Lookin.Core.Models;
using Lookin.Core.Safety;
using Lookin.Core.Scanning;
using Lookin.Core.Services;
using Lookin.Monitor.Contracts;
using Lookin.Monitor.Rules;
using Lookin.Monitor.Services;
using Lookin.Monitor.Storage;

namespace Lookin.App.Services;

public static class AppServices
{
    public static IVolumeDiscoveryService VolumeDiscovery { get; private set; } = null!;
    public static IDiskScanner Scanner { get; private set; } = null!;
    public static IPathSafetyGuard SafetyGuard { get; private set; } = null!;
    public static ILookinDatabase Database { get; private set; } = null!;
    public static IWatchRuleEvaluator RuleEvaluator { get; private set; } = null!;
    public static INotificationService Notifications { get; private set; } = null!;
    public static IBackgroundMonitorService BackgroundMonitor { get; private set; } = null!;
    public static ISpaceHogDetector SpaceHogs { get; private set; } = null!;
    public static ISafeCleanerService Cleaner { get; private set; } = null!;
    public static TrayService Tray { get; private set; } = null!;

    public static ConcurrentDictionary<string, ScanResult> ScansByDrive { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static ScanResult? LastScanResult { get; set; }

    public static void RecordScanResult(ScanResult result)
    {
        if (result != null)
        {
            ScansByDrive[result.Drive.DriveLetter] = result;
            LastScanResult = result;
        }
    }

    public static async Task InitializeAsync()
    {
        // 1. Instanciação direta em tempo de compilação dos serviços do Lookin.Core
        VolumeDiscovery = new VolumeDiscoveryService();
        SafetyGuard = new PathSafetyGuard();
        Scanner = new HybridDiskScanner();

        // 2. Instanciação direta dos serviços do Lookin.Monitor
        Database = new LookinDatabase();

        // REMOVIDO .ConfigureAwait(false) para continuar na UI Thread STA com message pump!
        await Database.InitializeAsync();

        RuleEvaluator = new WatchRuleEvaluator(Database);
        Notifications = new WindowsToastNotificationService();
        Notifications.Initialize();

        BackgroundMonitor = new BackgroundMonitorService(VolumeDiscovery, Database, RuleEvaluator, Notifications, Scanner);

        // 3. Instanciação direta dos serviços do Lookin.Cleanup
        SpaceHogs = new SpaceHogDetector();
        Cleaner = new SafeCleanerService(SafetyGuard, Database);

        // 4. Instanciar TrayService na UI Thread STA com message pump
        Tray = new TrayService();
        Tray.ConnectNotificationService(Notifications);

        // Iniciar Background Monitor
        try
        {
            BackgroundMonitor.Start();
        }
        catch
        {
            // Ignora falhas se threads em segundo plano falharem em ambiente restrito
        }
    }
}
