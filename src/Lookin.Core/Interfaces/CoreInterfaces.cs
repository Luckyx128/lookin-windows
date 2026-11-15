using Lookin.Core.Models;

namespace Lookin.Core.Interfaces;

public interface IVolumeDiscoveryService
{
    Task<IReadOnlyList<DriveOverview>> GetDrivesAsync(CancellationToken ct = default);
    Task<VssStorageInfo?> TryGetVssInfoAsync(string driveLetterOrRoot, CancellationToken ct = default);
    bool IsCurrentProcessElevated();
}

public interface IDiskScanner
{
    Task<ScanResult> ScanAsync(
        string rootPath,
        ScanMode mode = ScanMode.Auto,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default);
}

public interface IPathSafetyGuard
{
    PathSafetyResult EvaluatePath(string path);
    bool IsDeletionAllowed(string path);
}
