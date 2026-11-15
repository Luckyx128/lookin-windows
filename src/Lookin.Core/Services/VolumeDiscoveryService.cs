using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Security.Principal;
using Lookin.Core.Interfaces;
using Lookin.Core.Models;
using Lookin.Core.Scanning;

namespace Lookin.Core.Services;

public sealed class VolumeDiscoveryService : IVolumeDiscoveryService
{
    public VolumeDiscoveryService()
    {
    }

    public bool IsCurrentProcessElevated()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<DriveOverview>> GetDrivesAsync(CancellationToken ct = default)
    {
        return await Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();

            var driveInfos = DriveInfo.GetDrives();
            var diskHardwareMap = QueryStorageHardwareInfoSafe();
            bool isElevated = IsCurrentProcessElevated();

            var list = new List<DriveOverview>(driveInfos.Length);

            foreach (var di in driveInfos)
            {
                ct.ThrowIfCancellationRequested();

                string driveLetter = di.Name.TrimEnd('\\');
                string rootPath = di.Name.EndsWith('\\') ? di.Name : di.Name + "\\";

                char letterChar = '\0';
                if (driveLetter.Length >= 1 && char.IsLetter(driveLetter[0]))
                    letterChar = char.ToUpperInvariant(driveLetter[0]);

                bool isReady = false;
                string volumeLabel = string.Empty;
                string fileSystem = string.Empty;
                long totalBytes = 0;
                long freeBytes = 0;
                long usedBytes = 0;
                bool isNtfs = false;

                try
                {
                    isReady = di.IsReady;
                    if (isReady)
                    {
                        volumeLabel = di.VolumeLabel;
                        fileSystem = di.DriveFormat;
                        isNtfs = string.Equals(fileSystem, "NTFS", StringComparison.OrdinalIgnoreCase);

                        if (NativeMethods.GetDiskFreeSpaceExW(rootPath, out ulong freeCaller, out ulong total, out ulong totalFree))
                        {
                            totalBytes = (long)total;
                            freeBytes = (long)totalFree;
                        }
                        else
                        {
                            totalBytes = di.TotalSize;
                            freeBytes = di.TotalFreeSpace;
                        }

                        usedBytes = Math.Max(0, totalBytes - freeBytes);
                    }
                }
                catch
                {
                    // Drive may be unready or optical drive with no media
                }

                string mediaType = "Desconhecido";
                string modelName = string.Empty;

                if (letterChar != '\0' && diskHardwareMap.TryGetValue(letterChar, out var hw))
                {
                    mediaType = hw.MediaType;
                    modelName = hw.Model;
                }
                else
                {
                    mediaType = di.DriveType switch
                    {
                        DriveType.Removable => "USB / Removível",
                        DriveType.Fixed => "Disco Local",
                        DriveType.Network => "Unidade de Rede",
                        DriveType.CDRom => "CD/DVD-ROM",
                        DriveType.Ram => "RAM Disk",
                        _ => "Desconhecido"
                    };
                }

                long shadowUsed = -1;
                long shadowAllocated = -1;

                if (isElevated && isReady && isNtfs)
                {
                    try
                    {
                        var vss = await TryGetVssInfoAsync(driveLetter, ct).ConfigureAwait(false);
                        if (vss is not null)
                        {
                            shadowUsed = vss.UsedBytes;
                            shadowAllocated = vss.AllocatedBytes;
                        }
                    }
                    catch
                    {
                        // Safe fallback if VSS query throws
                    }
                }

                list.Add(new DriveOverview(
                    DriveLetter: driveLetter,
                    RootPath: rootPath,
                    VolumeLabel: volumeLabel,
                    FileSystem: fileSystem,
                    DriveType: di.DriveType,
                    TotalBytes: totalBytes,
                    FreeBytes: freeBytes,
                    UsedBytes: usedBytes,
                    IsNtfs: isNtfs,
                    IsReady: isReady,
                    MediaType: mediaType,
                    ModelName: modelName,
                    ShadowStorageUsedBytes: shadowUsed,
                    ShadowStorageAllocatedBytes: shadowAllocated
                ));
            }

            return (IReadOnlyList<DriveOverview>)list;
        }, ct).ConfigureAwait(false);
    }

    public async Task<VssStorageInfo?> TryGetVssInfoAsync(string driveLetterOrRoot, CancellationToken ct = default)
    {
        if (!IsCurrentProcessElevated())
            return null;

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            string clean = driveLetterOrRoot.Trim().TrimEnd('\\');
            if (clean.Length == 1 && char.IsLetter(clean[0]))
                clean += ":";

            // 1. Try WMI Win32_ShadowStorage
            try
            {
                var wmiResult = QueryVssFromWmi(clean);
                if (wmiResult is not null)
                    return wmiResult;
            }
            catch
            {
                // Fallback to CLI
            }

            // 2. Try vssadmin list shadowstorage
            try
            {
                return QueryVssFromVssAdmin(clean);
            }
            catch
            {
                return null;
            }
        }, ct).ConfigureAwait(false);
    }

    private static Dictionary<char, (string MediaType, string Model)> QueryStorageHardwareInfoSafe()
    {
        var result = new Dictionary<char, (string MediaType, string Model)>();

        // Primary: MSFT_Partition and MSFT_PhysicalDisk in root\Microsoft\Windows\Storage
        try
        {
            var partitionToDisk = new Dictionary<char, uint>();
            using (var partitionSearcher = new ManagementObjectSearcher(
                @"root\Microsoft\Windows\Storage",
                "SELECT DriveLetter, DiskNumber FROM MSFT_Partition WHERE DriveLetter IS NOT NULL"))
            {
                foreach (ManagementObject obj in partitionSearcher.Get())
                {
                    try
                    {
                        var dl = obj["DriveLetter"]?.ToString();
                        if (!string.IsNullOrEmpty(dl) && dl.Length == 1 && char.IsLetter(dl[0]))
                        {
                            if (obj["DiskNumber"] is uint diskNum)
                            {
                                partitionToDisk[char.ToUpperInvariant(dl[0])] = diskNum;
                            }
                        }
                    }
                    finally
                    {
                        obj.Dispose();
                    }
                }
            }

            var diskMap = new Dictionary<uint, (string MediaType, string Model)>();
            using (var diskSearcher = new ManagementObjectSearcher(
                @"root\Microsoft\Windows\Storage",
                "SELECT DeviceId, FriendlyName, Model, MediaType, BusType FROM MSFT_PhysicalDisk"))
            {
                foreach (ManagementObject obj in diskSearcher.Get())
                {
                    try
                    {
                        string? devIdStr = obj["DeviceId"]?.ToString();
                        if (uint.TryParse(devIdStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint diskNum))
                        {
                            ushort mediaTypeVal = obj["MediaType"] is ushort m ? m : (ushort)0;
                            ushort busTypeVal = obj["BusType"] is ushort b ? b : (ushort)0;
                            string model = (obj["Model"]?.ToString() ?? obj["FriendlyName"]?.ToString() ?? string.Empty).Trim();

                            string mediaType = "Desconhecido";
                            if (busTypeVal == 17 /* NVMe */)
                                mediaType = "NVMe SSD";
                            else if (mediaTypeVal == 4 /* SSD */)
                                mediaType = "SSD";
                            else if (mediaTypeVal == 3 /* HDD */)
                                mediaType = "HDD";
                            else if (busTypeVal == 7 /* USB */)
                                mediaType = "USB";
                            else if (mediaTypeVal == 5 /* SCM */)
                                mediaType = "SCM";

                            diskMap[diskNum] = (mediaType, model);
                        }
                    }
                    finally
                    {
                        obj.Dispose();
                    }
                }
            }

            foreach (var (letter, diskNum) in partitionToDisk)
            {
                if (diskMap.TryGetValue(diskNum, out var info))
                {
                    result[letter] = info;
                }
            }

            if (result.Count > 0)
                return result;
        }
        catch
        {
            // Silently fall through to CIMV2 query
        }

        // Secondary: Win32_DiskDrive in root\CIMV2
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT DeviceID, Model, InterfaceType, MediaType FROM Win32_DiskDrive");
            foreach (ManagementObject obj in searcher.Get())
            {
                try
                {
                    string model = (obj["Model"]?.ToString() ?? string.Empty).Trim();
                    string ifType = (obj["InterfaceType"]?.ToString() ?? string.Empty).Trim();
                    string media = (obj["MediaType"]?.ToString() ?? string.Empty).Trim();

                    string type = "Disco Local";
                    if (ifType.Contains("NVMe", StringComparison.OrdinalIgnoreCase) || model.Contains("NVMe", StringComparison.OrdinalIgnoreCase))
                        type = "NVMe SSD";
                    else if (media.Contains("SSD", StringComparison.OrdinalIgnoreCase) || model.Contains("SSD", StringComparison.OrdinalIgnoreCase))
                        type = "SSD";
                    else if (ifType.Contains("USB", StringComparison.OrdinalIgnoreCase))
                        type = "USB";
                    else if (media.Contains("Fixed", StringComparison.OrdinalIgnoreCase))
                        type = "HDD";

                    // Default to drive C if not mapped
                    if (!result.ContainsKey('C'))
                        result['C'] = (type, model);
                }
                finally
                {
                    obj.Dispose();
                }
            }
        }
        catch
        {
            // Best effort fallback
        }

        return result;
    }

    private static VssStorageInfo? QueryVssFromWmi(string driveLetter)
    {
        using var searcher = new ManagementObjectSearcher(
            "SELECT AllocatedSpace, UsedSpace, MaxSpace, Volume FROM Win32_ShadowStorage");

        long used = 0;
        long allocated = 0;
        long max = 0;
        bool found = false;

        foreach (ManagementObject obj in searcher.Get())
        {
            try
            {
                string? vol = obj["Volume"]?.ToString();
                // Check if volume references target drive or volume path
                if (vol is not null && (vol.Contains(driveLetter, StringComparison.OrdinalIgnoreCase) || vol.Length > 0))
                {
                    allocated = Convert.ToInt64(obj["AllocatedSpace"] ?? 0, CultureInfo.InvariantCulture);
                    used = Convert.ToInt64(obj["UsedSpace"] ?? 0, CultureInfo.InvariantCulture);
                    max = Convert.ToInt64(obj["MaxSpace"] ?? 0, CultureInfo.InvariantCulture);
                    found = true;
                    break;
                }
            }
            finally
            {
                obj.Dispose();
            }
        }

        if (!found)
            return null;

        int count = 0;
        try
        {
            using var countSearcher = new ManagementObjectSearcher("SELECT ID FROM Win32_ShadowCopy");
            count = countSearcher.Get().Count;
        }
        catch
        {
            // Count query optional
        }

        return new VssStorageInfo(driveLetter, used, allocated, max, count);
    }

    private static VssStorageInfo? QueryVssFromVssAdmin(string driveLetter)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "vssadmin.exe",
            Arguments = $"list shadowstorage /for={driveLetter}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi);
        if (proc is null)
            return null;

        string stdout = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(3000);

        if (string.IsNullOrWhiteSpace(stdout))
            return null;

        long used = ParseVssAdminBytes(stdout, "usado", "used");
        long allocated = ParseVssAdminBytes(stdout, "alocado", "allocated");
        long max = ParseVssAdminBytes(stdout, "máximo", "maximum");

        if (used == 0 && allocated == 0 && max == 0)
            return null;

        int shadowCount = 0;
        try
        {
            var countPsi = new ProcessStartInfo
            {
                FileName = "vssadmin.exe",
                Arguments = $"list shadows /for={driveLetter}",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var countProc = Process.Start(countPsi);
            if (countProc is not null)
            {
                string countOut = countProc.StandardOutput.ReadToEnd();
                countProc.WaitForExit(3000);
                var lines = countOut.Split('\n');
                foreach (var line in lines)
                {
                    if (line.Contains("ID do conjunto de cópias de sombra", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("Shadow Copy Set ID", StringComparison.OrdinalIgnoreCase))
                    {
                        shadowCount++;
                    }
                }
            }
        }
        catch
        {
            // Ignore shadow count error
        }

        return new VssStorageInfo(driveLetter, used, allocated, max, shadowCount);
    }

    private static long ParseVssAdminBytes(string output, string ptKeyword, string enKeyword)
    {
        using var reader = new StringReader(output);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Contains(ptKeyword, StringComparison.OrdinalIgnoreCase) ||
                line.Contains(enKeyword, StringComparison.OrdinalIgnoreCase))
            {
                int colonIdx = line.IndexOf(':');
                if (colonIdx >= 0)
                {
                    string valPart = line[(colonIdx + 1)..].Trim();
                    int parenIdx = valPart.IndexOf('(');
                    if (parenIdx >= 0)
                        valPart = valPart[..parenIdx].Trim();

                    return ParseByteString(valPart);
                }
            }
        }

        return 0;
    }

    private static long ParseByteString(string text)
    {
        text = text.Trim();
        if (string.IsNullOrEmpty(text))
            return 0;

        string[] parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return 0;

        if (parts.Length == 1 && long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long exactBytes))
            return exactBytes;

        if (parts.Length >= 2 && double.TryParse(parts[0].Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
        {
            string unit = parts[1].ToUpperInvariant();
            if (unit.StartsWith("KB") || unit.StartsWith("K"))
                return (long)(num * 1024);
            if (unit.StartsWith("MB") || unit.StartsWith("M"))
                return (long)(num * 1024 * 1024);
            if (unit.StartsWith("GB") || unit.StartsWith("G"))
                return (long)(num * 1024 * 1024 * 1024);
            if (unit.StartsWith("TB") || unit.StartsWith("T"))
                return (long)(num * 1024L * 1024 * 1024 * 1024);
            if (unit.StartsWith("B"))
                return (long)num;
        }

        return 0;
    }
}
