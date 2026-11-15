using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Lookin.Core.Interfaces;
using Lookin.Core.Models;
using Lookin.Core.Services;

namespace Lookin.Core.Scanning;

public sealed class FastWin32Scanner : IDiskScanner
{
    private sealed class ScanEntry
    {
        public string Name = string.Empty;
        public long SizeOnDisk;
        public long LogicalSize;
        public long CreatedUtcTicks;
        public long ModifiedUtcTicks;
        public long AccessedUtcTicks;
        public FileCategory Category;
        public ScanNodeFlags Flags;
        public List<ScanEntry>? Children;
    }

    public FastWin32Scanner()
    {
    }

    public async Task<ScanResult> ScanAsync(
        string rootPath,
        ScanMode mode = ScanMode.Win32Fast,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        var stopwatch = Stopwatch.StartNew();

        string normalizedRoot = NormalizePath(rootPath);
        var volService = new VolumeDiscoveryService();
        var drives = await volService.GetDrivesAsync(ct).ConfigureAwait(false);
        var drive = FindDriveForPath(drives, normalizedRoot);

        long filesScanned = 0;
        long dirsScanned = 0;
        long bytesAccounted = 0;
        long cloudPlaceholderBytes = 0;
        long hardlinkSavedBytes = 0;
        string currentScanningPath = normalizedRoot;

        var inaccessiblePaths = new ConcurrentBag<string>();
        var seenHardlinks = new ConcurrentDictionary<(uint VolumeSerial, ulong FileIndex), byte>();

        // Background progress reporter throttled to ~150ms
        using var progressCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var progressTask = Task.Run(async () =>
        {
            var pTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(150));
            try
            {
                while (await pTimer.WaitForNextTickAsync(progressCts.Token).ConfigureAwait(false))
                {
                    long fCount = Volatile.Read(ref filesScanned);
                    long dCount = Volatile.Read(ref dirsScanned);
                    long bCount = Volatile.Read(ref bytesAccounted);
                    string cPath = Volatile.Read(ref currentScanningPath);
                    var elapsed = stopwatch.Elapsed;
                    double fps = elapsed.TotalSeconds > 0.05 ? fCount / elapsed.TotalSeconds : 0;

                    progress?.Report(new ScanProgress(
                        RootPath: normalizedRoot,
                        Mode: ScanMode.Win32Fast,
                        FilesScanned: fCount,
                        DirectoriesScanned: dCount,
                        BytesAccounted: bCount,
                        CurrentPath: cPath,
                        Elapsed: elapsed,
                        FilesPerSecond: fps
                    ));
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                pTimer.Dispose();
            }
        }, CancellationToken.None);

        ScanEntry rootEntry = new()
        {
            Name = normalizedRoot,
            Flags = ScanNodeFlags.IsDirectory,
            Category = FileCategory.System,
            Children = new List<ScanEntry>()
        };

        try
        {
            // Scan level 1 and 2 to populate work items for parallelization
            var subtreesToScan = new List<(string DirPath, ScanEntry ParentEntry)>();
            ScanDirectorySync(
                normalizedRoot,
                rootEntry,
                maxDepth: 2,
                currentDepth: 0,
                subtreesToScan,
                inaccessiblePaths,
                seenHardlinks,
                ref filesScanned,
                ref dirsScanned,
                ref bytesAccounted,
                ref cloudPlaceholderBytes,
                ref hardlinkSavedBytes,
                ref currentScanningPath,
                ct);

            // Parallelize remaining subtrees
            if (subtreesToScan.Count > 0)
            {
                var parallelOptions = new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 16),
                    CancellationToken = ct
                };

                Parallel.ForEach(subtreesToScan, parallelOptions, item =>
                {
                    ct.ThrowIfCancellationRequested();
                    ScanSubtreeRecursive(
                        item.DirPath,
                        item.ParentEntry,
                        inaccessiblePaths,
                        seenHardlinks,
                        ref filesScanned,
                        ref dirsScanned,
                        ref bytesAccounted,
                        ref cloudPlaceholderBytes,
                        ref hardlinkSavedBytes,
                        ref currentScanningPath,
                        ct);
                });
            }
        }
        finally
        {
            progressCts.Cancel();
            try
            {
                await progressTask.ConfigureAwait(false);
            }
            catch
            {
            }
        }

        stopwatch.Stop();

        // Final progress report
        long totalFiles = Volatile.Read(ref filesScanned);
        long totalDirs = Volatile.Read(ref dirsScanned);
        progress?.Report(new ScanProgress(
            RootPath: normalizedRoot,
            Mode: ScanMode.Win32Fast,
            FilesScanned: totalFiles,
            DirectoriesScanned: totalDirs,
            BytesAccounted: Volatile.Read(ref bytesAccounted),
            CurrentPath: normalizedRoot,
            Elapsed: stopwatch.Elapsed,
            FilesPerSecond: stopwatch.Elapsed.TotalSeconds > 0 ? totalFiles / stopwatch.Elapsed.TotalSeconds : 0,
            PercentEstimate: 100.0
        ));

        // Flatten tree and aggregate bottom-up
        var nodes = FlattenTreeBottomUp(rootEntry, normalizedRoot);

        long accountedOnDisk = nodes.Length > 0 ? nodes[0].SizeOnDisk : 0;
        long accountedLogical = nodes.Length > 0 ? nodes[0].LogicalSize : 0;
        long protectedGapBytes = Math.Max(0, drive.UsedBytes - accountedOnDisk);

        VssStorageInfo? vss = null;
        if (volService.IsCurrentProcessElevated() && drive.IsNtfs)
        {
            try
            {
                vss = await volService.TryGetVssInfoAsync(drive.DriveLetter, ct).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        return new ScanResult
        {
            RootPath = normalizedRoot,
            Drive = drive,
            ModeUsed = ScanMode.Win32Fast,
            ScannedAt = DateTimeOffset.UtcNow,
            Duration = stopwatch.Elapsed,
            AccountedOnDiskBytes = accountedOnDisk,
            AccountedLogicalBytes = accountedLogical,
            CloudPlaceholderBytes = cloudPlaceholderBytes,
            HardlinkSavedBytes = hardlinkSavedBytes,
            ProtectedGapBytes = protectedGapBytes,
            VssInfo = vss,
            InaccessiblePaths = inaccessiblePaths.Distinct().ToList(),
            Nodes = nodes
        };
    }

    private static void ScanDirectorySync(
        string dirPath,
        ScanEntry parentEntry,
        int maxDepth,
        int currentDepth,
        List<(string DirPath, ScanEntry ParentEntry)> subtreesToScan,
        ConcurrentBag<string> inaccessiblePaths,
        ConcurrentDictionary<(uint VolumeSerial, ulong FileIndex), byte> seenHardlinks,
        ref long filesScanned,
        ref long dirsScanned,
        ref long bytesAccounted,
        ref long cloudPlaceholderBytes,
        ref long hardlinkSavedBytes,
        ref string currentScanningPath,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Volatile.Write(ref currentScanningPath, dirPath);

        string searchMask = BuildWin32SearchPath(dirPath);
        using var hFind = NativeMethods.FindFirstFileExW(
            searchMask,
            NativeMethods.FINDEX_INFO_LEVELS.FindExInfoBasic,
            out var findData,
            NativeMethods.FINDEX_SEARCH_OPS.FindExSearchNameMatch,
            IntPtr.Zero,
            NativeMethods.FIND_FIRST_EX_LARGE_FETCH);

        if (hFind.IsInvalid)
        {
            inaccessiblePaths.Add(dirPath);
            return;
        }

        Interlocked.Increment(ref dirsScanned);

        var localChildren = new List<ScanEntry>();

        do
        {
            string name = findData.cFileName;
            if (name == "." || name == "..")
                continue;

            uint attrs = findData.dwFileAttributes;
            bool isDir = (attrs & NativeMethods.FILE_ATTRIBUTE_DIRECTORY) != 0;
            string itemFullPath = Path.Combine(dirPath, name);

            if (isDir)
            {
                bool isReparse = (attrs & NativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0;
                uint tag = findData.dwReserved0;

                bool isJunctionOrSymlink = isReparse && (
                    tag == NativeMethods.IO_REPARSE_TAG_MOUNT_POINT ||
                    tag == NativeMethods.IO_REPARSE_TAG_SYMLINK ||
                    tag == NativeMethods.IO_REPARSE_TAG_GLOBAL_REPARSE ||
                    tag == NativeMethods.IO_REPARSE_TAG_APPEXECLINK);

                var dirEntry = new ScanEntry
                {
                    Name = name,
                    CreatedUtcTicks = FileTimeToUtcTicks(findData.ftCreationTime),
                    ModifiedUtcTicks = FileTimeToUtcTicks(findData.ftLastWriteTime),
                    AccessedUtcTicks = FileTimeToUtcTicks(findData.ftLastAccessTime),
                    Category = FileCategory.System,
                    Flags = ScanNodeFlags.IsDirectory |
                            ((attrs & (NativeMethods.FILE_ATTRIBUTE_HIDDEN | NativeMethods.FILE_ATTRIBUTE_SYSTEM)) != 0 ? ScanNodeFlags.IsHiddenOrSystem : ScanNodeFlags.None) |
                            (isJunctionOrSymlink ? ScanNodeFlags.IsReparseSkipped : ScanNodeFlags.None),
                    Children = new List<ScanEntry>()
                };

                localChildren.Add(dirEntry);

                if (!isJunctionOrSymlink)
                {
                    if (currentDepth < maxDepth)
                    {
                        ScanDirectorySync(
                            itemFullPath,
                            dirEntry,
                            maxDepth,
                            currentDepth + 1,
                            subtreesToScan,
                            inaccessiblePaths,
                            seenHardlinks,
                            ref filesScanned,
                            ref dirsScanned,
                            ref bytesAccounted,
                            ref cloudPlaceholderBytes,
                            ref hardlinkSavedBytes,
                            ref currentScanningPath,
                            ct);
                    }
                    else
                    {
                        subtreesToScan.Add((itemFullPath, dirEntry));
                    }
                }
            }
            else
            {
                var fileEntry = ProcessFileEntry(
                    dirPath,
                    name,
                    itemFullPath,
                    findData,
                    seenHardlinks,
                    ref filesScanned,
                    ref bytesAccounted,
                    ref cloudPlaceholderBytes,
                    ref hardlinkSavedBytes);

                localChildren.Add(fileEntry);
            }

        } while (NativeMethods.FindNextFileW(hFind, out findData));

        lock (parentEntry)
        {
            parentEntry.Children ??= new List<ScanEntry>();
            parentEntry.Children.AddRange(localChildren);
        }
    }

    private static void ScanSubtreeRecursive(
        string dirPath,
        ScanEntry parentEntry,
        ConcurrentBag<string> inaccessiblePaths,
        ConcurrentDictionary<(uint VolumeSerial, ulong FileIndex), byte> seenHardlinks,
        ref long filesScanned,
        ref long dirsScanned,
        ref long bytesAccounted,
        ref long cloudPlaceholderBytes,
        ref long hardlinkSavedBytes,
        ref string currentScanningPath,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Volatile.Write(ref currentScanningPath, dirPath);

        string searchMask = BuildWin32SearchPath(dirPath);
        using var hFind = NativeMethods.FindFirstFileExW(
            searchMask,
            NativeMethods.FINDEX_INFO_LEVELS.FindExInfoBasic,
            out var findData,
            NativeMethods.FINDEX_SEARCH_OPS.FindExSearchNameMatch,
            IntPtr.Zero,
            NativeMethods.FIND_FIRST_EX_LARGE_FETCH);

        if (hFind.IsInvalid)
        {
            inaccessiblePaths.Add(dirPath);
            return;
        }

        Interlocked.Increment(ref dirsScanned);

        var subDirs = new List<(string FullPath, ScanEntry Entry)>();
        var localChildren = new List<ScanEntry>();

        do
        {
            string name = findData.cFileName;
            if (name == "." || name == "..")
                continue;

            uint attrs = findData.dwFileAttributes;
            bool isDir = (attrs & NativeMethods.FILE_ATTRIBUTE_DIRECTORY) != 0;
            string itemFullPath = Path.Combine(dirPath, name);

            if (isDir)
            {
                bool isReparse = (attrs & NativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0;
                uint tag = findData.dwReserved0;

                bool isJunctionOrSymlink = isReparse && (
                    tag == NativeMethods.IO_REPARSE_TAG_MOUNT_POINT ||
                    tag == NativeMethods.IO_REPARSE_TAG_SYMLINK ||
                    tag == NativeMethods.IO_REPARSE_TAG_GLOBAL_REPARSE ||
                    tag == NativeMethods.IO_REPARSE_TAG_APPEXECLINK);

                var dirEntry = new ScanEntry
                {
                    Name = name,
                    CreatedUtcTicks = FileTimeToUtcTicks(findData.ftCreationTime),
                    ModifiedUtcTicks = FileTimeToUtcTicks(findData.ftLastWriteTime),
                    AccessedUtcTicks = FileTimeToUtcTicks(findData.ftLastAccessTime),
                    Category = FileCategory.System,
                    Flags = ScanNodeFlags.IsDirectory |
                            ((attrs & (NativeMethods.FILE_ATTRIBUTE_HIDDEN | NativeMethods.FILE_ATTRIBUTE_SYSTEM)) != 0 ? ScanNodeFlags.IsHiddenOrSystem : ScanNodeFlags.None) |
                            (isJunctionOrSymlink ? ScanNodeFlags.IsReparseSkipped : ScanNodeFlags.None),
                    Children = new List<ScanEntry>()
                };

                localChildren.Add(dirEntry);

                if (!isJunctionOrSymlink)
                {
                    subDirs.Add((itemFullPath, dirEntry));
                }
            }
            else
            {
                var fileEntry = ProcessFileEntry(
                    dirPath,
                    name,
                    itemFullPath,
                    findData,
                    seenHardlinks,
                    ref filesScanned,
                    ref bytesAccounted,
                    ref cloudPlaceholderBytes,
                    ref hardlinkSavedBytes);

                localChildren.Add(fileEntry);
            }

        } while (NativeMethods.FindNextFileW(hFind, out findData));

        parentEntry.Children = localChildren;

        // Recurse into children directories
        foreach (var sub in subDirs)
        {
            ScanSubtreeRecursive(
                sub.FullPath,
                sub.Entry,
                inaccessiblePaths,
                seenHardlinks,
                ref filesScanned,
                ref dirsScanned,
                ref bytesAccounted,
                ref cloudPlaceholderBytes,
                ref hardlinkSavedBytes,
                ref currentScanningPath,
                ct);
        }
    }

    private static ScanEntry ProcessFileEntry(
        string dirPath,
        string name,
        string fullPath,
        NativeMethods.WIN32_FIND_DATA findData,
        ConcurrentDictionary<(uint VolumeSerial, ulong FileIndex), byte> seenHardlinks,
        ref long filesScanned,
        ref long bytesAccounted,
        ref long cloudPlaceholderBytes,
        ref long hardlinkSavedBytes)
    {
        uint attrs = findData.dwFileAttributes;
        uint tag = findData.dwReserved0;
        long logicalSize = ((long)findData.nFileSizeHigh << 32) | findData.nFileSizeLow;
        long sizeOnDisk = logicalSize;

        var flags = ScanNodeFlags.None;
        if ((attrs & (NativeMethods.FILE_ATTRIBUTE_HIDDEN | NativeMethods.FILE_ATTRIBUTE_SYSTEM)) != 0)
            flags |= ScanNodeFlags.IsHiddenOrSystem;

        // 1. OneDrive / Cloud placeholder detection
        bool isCloud = (attrs & (NativeMethods.FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS |
                                 NativeMethods.FILE_ATTRIBUTE_RECALL_ON_OPEN |
                                 NativeMethods.FILE_ATTRIBUTE_OFFLINE)) != 0 ||
                       ((attrs & NativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0 &&
                        (tag == NativeMethods.IO_REPARSE_TAG_FILE_PLACEHOLDER ||
                         tag == NativeMethods.IO_REPARSE_TAG_ONEDRIVE ||
                         (tag & 0xFFFF0000) == 0x90000000));

        if (isCloud)
        {
            sizeOnDisk = 0;
            flags |= ScanNodeFlags.IsCloudPlaceholder;
            Interlocked.Add(ref cloudPlaceholderBytes, logicalSize);
        }
        else
        {
            // 2. Compressed / Sparse / WOF detection
            bool isCompressed = (attrs & NativeMethods.FILE_ATTRIBUTE_COMPRESSED) != 0;
            bool isSparse = (attrs & NativeMethods.FILE_ATTRIBUTE_SPARSE_FILE) != 0;
            bool isWof = (attrs & NativeMethods.FILE_ATTRIBUTE_REPARSE_POINT) != 0 &&
                         tag == NativeMethods.IO_REPARSE_TAG_WOF;

            if (isCompressed) flags |= ScanNodeFlags.IsCompressed;
            if (isSparse) flags |= ScanNodeFlags.IsSparse;

            if (isCompressed || isSparse || isWof)
            {
                uint realHigh;
                string win32Path = BuildWin32LongPath(fullPath);
                uint realLow = NativeMethods.GetCompressedFileSizeW(win32Path, out realHigh);
                if (realLow != NativeMethods.INVALID_FILE_SIZE || Marshal.GetLastWin32Error() == 0)
                {
                    sizeOnDisk = ((long)realHigh << 32) | realLow;
                }
            }

            // 3. Hardlink deduplication in WinSxS or similar servicing stores
            if (dirPath.Contains("\\Windows\\WinSxS", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    string win32Path = BuildWin32LongPath(fullPath);
                    using var hFile = NativeMethods.CreateFileW(
                        win32Path,
                        NativeMethods.FILE_READ_ATTRIBUTES,
                        NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE | NativeMethods.FILE_SHARE_DELETE,
                        IntPtr.Zero,
                        NativeMethods.OPEN_EXISTING,
                        NativeMethods.FILE_FLAG_BACKUP_SEMANTICS,
                        IntPtr.Zero);

                    if (!hFile.IsInvalid && NativeMethods.GetFileInformationByHandle(hFile, out var info))
                    {
                        if (info.nNumberOfLinks > 1)
                        {
                            var linkKey = (
                                VolumeSerial: info.dwVolumeSerialNumber,
                                FileIndex: ((ulong)info.nFileIndexHigh << 32) | info.nFileIndexLow
                            );

                            if (!seenHardlinks.TryAdd(linkKey, 0))
                            {
                                // Duplicate link already counted!
                                flags |= ScanNodeFlags.IsHardlinkDeduplicated;
                                Interlocked.Add(ref hardlinkSavedBytes, sizeOnDisk);
                                sizeOnDisk = 0;
                            }
                        }
                    }
                }
                catch
                {
                    // Proceed with standard accounting if handle open fails
                }
            }
        }

        Interlocked.Increment(ref filesScanned);
        Interlocked.Add(ref bytesAccounted, sizeOnDisk);

        var category = CategoryClassifier.Classify(name, dirPath);

        return new ScanEntry
        {
            Name = name,
            SizeOnDisk = sizeOnDisk,
            LogicalSize = logicalSize,
            CreatedUtcTicks = FileTimeToUtcTicks(findData.ftCreationTime),
            ModifiedUtcTicks = FileTimeToUtcTicks(findData.ftLastWriteTime),
            AccessedUtcTicks = FileTimeToUtcTicks(findData.ftLastAccessTime),
            Category = category,
            Flags = flags,
            Children = null
        };
    }

    private static ScanNode[] FlattenTreeBottomUp(ScanEntry rootEntry, string rootPath)
    {
        // 1. Traverse and assign indices in Breadth-First Order
        // BFS ensures that every child has an index strictly greater than its parent.
        int totalNodes = CountEntries(rootEntry);
        var nodes = new ScanNode[totalNodes];

        var queue = new Queue<(ScanEntry Entry, int Index)>();
        queue.Enqueue((rootEntry, 0));

        nodes[0] = new ScanNode
        {
            Name = rootPath,
            ParentIndex = -1,
            FirstChildIndex = -1,
            NextSiblingIndex = -1,
            Category = FileCategory.System,
            Flags = ScanNodeFlags.IsDirectory
        };

        int nextIndex = 1;

        while (queue.Count > 0)
        {
            var (entry, currentIdx) = queue.Dequeue();

            if (entry.Children is { Count: > 0 })
            {
                int firstChildIdx = nextIndex;
                nextIndex += entry.Children.Count;
                nodes[currentIdx].FirstChildIndex = firstChildIdx;

                for (int k = 0; k < entry.Children.Count; k++)
                {
                    int childIdx = firstChildIdx + k;
                    var ch = entry.Children[k];

                    nodes[childIdx] = new ScanNode
                    {
                        Name = ch.Name,
                        ParentIndex = currentIdx,
                        FirstChildIndex = -1,
                        NextSiblingIndex = (k + 1 < entry.Children.Count) ? childIdx + 1 : -1,
                        SizeOnDisk = ch.SizeOnDisk,
                        LogicalSize = ch.LogicalSize,
                        CreatedUtcTicks = ch.CreatedUtcTicks,
                        ModifiedUtcTicks = ch.ModifiedUtcTicks,
                        AccessedUtcTicks = ch.AccessedUtcTicks,
                        Category = ch.Category,
                        Flags = ch.Flags
                    };

                    if (ch.Children is { Count: > 0 })
                    {
                        queue.Enqueue((ch, childIdx));
                    }
                }
            }
        }

        // 2. Bottom-up aggregation pass (Length - 1 down to 1)
        for (int i = nodes.Length - 1; i >= 1; i--)
        {
            int parent = nodes[i].ParentIndex;
            if (parent >= 0)
            {
                nodes[parent].SizeOnDisk += nodes[i].SizeOnDisk;
                nodes[parent].LogicalSize += nodes[i].LogicalSize;

                if (nodes[i].IsDirectory)
                {
                    nodes[parent].FolderCount += 1 + nodes[i].FolderCount;
                    nodes[parent].FileCount += nodes[i].FileCount;
                }
                else
                {
                    nodes[parent].FileCount += 1;
                }
            }
        }

        return nodes;
    }

    private static int CountEntries(ScanEntry entry)
    {
        int count = 1;
        if (entry.Children is not null)
        {
            foreach (var ch in entry.Children)
                count += CountEntries(ch);
        }
        return count;
    }

    private static string NormalizePath(string path)
    {
        string p = Path.GetFullPath(path.Trim());
        return p.Length > 3 ? p.TrimEnd('\\') : p.EndsWith('\\') ? p : p + "\\";
    }

    private static string BuildWin32SearchPath(string dirPath)
    {
        string p = BuildWin32LongPath(dirPath);
        return p.EndsWith('\\') ? p + "*" : p + "\\*";
    }

    private static string BuildWin32LongPath(string path)
    {
        if (path.StartsWith(@"\\?\"))
            return path;

        if (path.StartsWith(@"\\"))
            return @"\\?\UNC\" + path[2..];

        return @"\\?\" + path;
    }

    private static long FileTimeToUtcTicks(System.Runtime.InteropServices.ComTypes.FILETIME ft)
    {
        long high = (long)ft.dwHighDateTime << 32;
        long low = (uint)ft.dwLowDateTime;
        long fileTime = high | low;
        try
        {
            return DateTimeOffset.FromFileTime(fileTime).UtcTicks;
        }
        catch
        {
            return 0;
        }
    }

    private static DriveOverview FindDriveForPath(IReadOnlyList<DriveOverview> drives, string path)
    {
        string root = Path.GetPathRoot(path) ?? string.Empty;
        foreach (var d in drives)
        {
            if (string.Equals(d.RootPath.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(d.DriveLetter, root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                return d;
            }
        }

        return new DriveOverview(
            DriveLetter: root.TrimEnd('\\'),
            RootPath: root,
            VolumeLabel: "Volume Local",
            FileSystem: "NTFS",
            DriveType: DriveType.Fixed,
            TotalBytes: 0,
            FreeBytes: 0,
            UsedBytes: 0,
            IsNtfs: true,
            IsReady: true
        );
    }
}
