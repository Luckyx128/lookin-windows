namespace Lookin.Core.Models;

public enum FileCategory : byte
{
    Other = 0,
    System = 1,
    AppsAndGames = 2,
    Videos = 3,
    Documents = 4,
    DevAndCaches = 5,
    InstallersAndImages = 6,
    BackupsAndVms = 7,
    PhotosAndImages = 8,
    Audio = 9
}

public enum ScanMode : byte
{
    Auto = 0,
    Win32Fast = 1,
    NtfsMftTurbo = 2
}

[Flags]
public enum ScanNodeFlags : ushort
{
    None = 0,
    IsDirectory = 1 << 0,
    IsCloudPlaceholder = 1 << 1,
    IsCompressed = 1 << 2,
    IsSparse = 1 << 3,
    IsHardlinkDeduplicated = 1 << 4,
    IsProtected = 1 << 5,
    IsReparseSkipped = 1 << 6,
    IsHiddenOrSystem = 1 << 7
}

public enum PathSafetyLevel : byte
{
    Safe = 0,
    Caution = 1,
    BlockedSystemCritical = 2
}

public struct ScanNode
{
    public string Name;
    public int ParentIndex;
    public int FirstChildIndex;
    public int NextSiblingIndex;
    public long SizeOnDisk;
    public long LogicalSize;
    public long CreatedUtcTicks;
    public long ModifiedUtcTicks;
    public long AccessedUtcTicks;
    public int FileCount;
    public int FolderCount;
    public FileCategory Category;
    public ScanNodeFlags Flags;

    public readonly bool IsDirectory => (Flags & ScanNodeFlags.IsDirectory) != 0;
    public readonly bool IsCloudPlaceholder => (Flags & ScanNodeFlags.IsCloudPlaceholder) != 0;
    public readonly bool IsCompressed => (Flags & ScanNodeFlags.IsCompressed) != 0;
    public readonly bool IsSparse => (Flags & ScanNodeFlags.IsSparse) != 0;
    public readonly bool IsProtected => (Flags & ScanNodeFlags.IsProtected) != 0;
}

public sealed record DriveOverview(
    string DriveLetter,
    string RootPath,
    string VolumeLabel,
    string FileSystem,
    DriveType DriveType,
    long TotalBytes,
    long FreeBytes,
    long UsedBytes,
    bool IsNtfs,
    bool IsReady,
    string MediaType = "Desconhecido",
    string ModelName = "",
    long ShadowStorageUsedBytes = -1,
    long ShadowStorageAllocatedBytes = -1)
{
    public double UsedPercentage => TotalBytes > 0 ? (double)UsedBytes / TotalBytes * 100.0 : 0.0;
    public double FreePercentage => TotalBytes > 0 ? (double)FreeBytes / TotalBytes * 100.0 : 0.0;
}

public sealed record VssStorageInfo(
    string VolumePath,
    long UsedBytes,
    long AllocatedBytes,
    long MaxBytes,
    int ShadowCopyCount);

public sealed record ScanProgress(
    string RootPath,
    ScanMode Mode,
    long FilesScanned,
    long DirectoriesScanned,
    long BytesAccounted,
    string CurrentPath,
    TimeSpan Elapsed,
    double FilesPerSecond,
    double? PercentEstimate = null);

public sealed record CategorySummary(
    FileCategory Category,
    string DisplayName,
    string ColorHex,
    long SizeOnDisk,
    long LogicalSize,
    int FileCount);

public sealed record FolderSummary(
    int NodeIndex,
    string FullPath,
    string Name,
    long SizeOnDisk,
    long LogicalSize,
    int FileCount,
    int FolderCount,
    DateTimeOffset ModifiedAt);

public sealed record PathSafetyResult(
    PathSafetyLevel Level,
    string Reason);
