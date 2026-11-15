using Lookin.Core.Interfaces;
using Lookin.Core.Models;
using Lookin.Core.Services;

namespace Lookin.Core.Scanning;

public sealed class HybridDiskScanner : IDiskScanner
{
    private readonly FastWin32Scanner _win32Scanner;
    private readonly NtfsMftScanner _mftScanner;
    private readonly VolumeDiscoveryService _volumeDiscovery;

    public HybridDiskScanner()
    {
        _win32Scanner = new FastWin32Scanner();
        _mftScanner = new NtfsMftScanner();
        _volumeDiscovery = new VolumeDiscoveryService();
    }

    public async Task<ScanResult> ScanAsync(
        string rootPath,
        ScanMode mode = ScanMode.Auto,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        switch (mode)
        {
            case ScanMode.Win32Fast:
                return await _win32Scanner.ScanAsync(rootPath, ScanMode.Win32Fast, progress, ct).ConfigureAwait(false);

            case ScanMode.NtfsMftTurbo:
                return await _mftScanner.ScanAsync(rootPath, ScanMode.NtfsMftTurbo, progress, ct).ConfigureAwait(false);

            case ScanMode.Auto:
            default:
            {
                bool isElevated = _volumeDiscovery.IsCurrentProcessElevated();
                bool isNtfs = false;
                bool isDriveRoot = false;

                try
                {
                    string fullPath = Path.GetFullPath(rootPath.Trim());
                    string? root = Path.GetPathRoot(fullPath);
                    isDriveRoot = !string.IsNullOrEmpty(root) &&
                                  string.Equals(fullPath.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

                    var di = new DriveInfo(root ?? fullPath);
                    isNtfs = di.IsReady && string.Equals(di.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
                }
                catch
                {
                    isNtfs = false;
                }

                if (isElevated && isNtfs && isDriveRoot)
                {
                    try
                    {
                        return await _mftScanner.ScanAsync(rootPath, ScanMode.NtfsMftTurbo, progress, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        // Safe fallback to fast Win32 scan if MFT fails
                        return await _win32Scanner.ScanAsync(rootPath, ScanMode.Win32Fast, progress, ct).ConfigureAwait(false);
                    }
                }

                return await _win32Scanner.ScanAsync(rootPath, ScanMode.Win32Fast, progress, ct).ConfigureAwait(false);
            }
        }
    }
}
