using Lookin.Core.Models;

namespace Lookin.Cleanup.Contracts;

public enum SpaceHogSafety
{
    SafeToClean = 0,
    ReviewRecommended = 1,
    SystemManagedInfoOnly = 2
}

public sealed record SpaceHogCandidate(
    string Id,
    string Title,
    string Description,
    string CategoryName,
    SpaceHogSafety Safety,
    long ReclaimableBytes,
    int ItemCount,
    IReadOnlyList<string> TargetPaths,
    string? GuidanceCommand = null);

public sealed record DuplicateGroup(
    string HashHex,
    long FileSizeBytes,
    long WastedBytes,
    IReadOnlyList<string> FilePaths);

public sealed record CleanupExecutionResult(
    int DeletedCount,
    int FailedCount,
    long FreedBytes,
    IReadOnlyList<string> Errors);

public interface ISpaceHogDetector
{
    Task<IReadOnlyList<SpaceHogCandidate>> DetectAsync(
        IEnumerable<ScanResult>? availableScans = null,
        CancellationToken ct = default);

    Task<IReadOnlyList<DuplicateGroup>> FindLargeDuplicatesAsync(
        IEnumerable<ScanResult> scans,
        long minFileSizeBytes = 10L * 1024 * 1024,
        int maxGroups = 100,
        IProgress<string>? progress = null,
        CancellationToken ct = default);
}

public interface ISafeCleanerService
{
    Task<CleanupExecutionResult> DeletePathsAsync(
        IEnumerable<string> paths,
        bool moveToRecycleBin = true,
        CancellationToken ct = default);

    Task<CleanupExecutionResult> EmptyRecycleBinAsync(
        string? driveLetter = null,
        CancellationToken ct = default);
}
