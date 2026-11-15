using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Lookin.Core.Interfaces;
using Lookin.Core.Models;
using Lookin.Core.Services;

namespace Lookin.Core.Scanning;

public sealed class NtfsMftScanner : IDiskScanner
{
    private sealed class RawRecordInfo
    {
        public ulong RecordNumber;
        public bool IsDirectory;
        public ulong ParentRecordNumber;
        public string Name = string.Empty;
        public byte Namespace;
        public long SizeOnDisk;
        public long LogicalSize;
        public long CreatedUtcTicks;
        public long ModifiedUtcTicks;
        public long AccessedUtcTicks;
        public uint ReparseTag;
        public ScanNodeFlags Flags;
        public FileCategory Category;
    }

    public NtfsMftScanner()
    {
    }

    public async Task<ScanResult> ScanAsync(
        string rootPath,
        ScanMode mode = ScanMode.NtfsMftTurbo,
        IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        // Se rootPath não for raiz de volume (ex: C:\Pasta), faça fallback para FastWin32Scanner
        if (!IsVolumeRoot(rootPath))
        {
            var fallback = new FastWin32Scanner();
            return await fallback.ScanAsync(rootPath, ScanMode.Win32Fast, progress, ct).ConfigureAwait(false);
        }

        var volService = new VolumeDiscoveryService();
        bool isElevated = volService.IsCurrentProcessElevated();

        if (!isElevated)
        {
            return await ScanViaMftHelperAsync(rootPath, ct).ConfigureAwait(false);
        }

        return await Task.Run(() => ScanDirectMft(rootPath, progress, ct), ct).ConfigureAwait(false);
    }

    private static async Task<ScanResult> ScanViaMftHelperAsync(string rootPath, CancellationToken ct)
    {
        string pipeName = $"LookinMft_{Guid.NewGuid():N}";
        string helperExe = FindMftHelperExecutable();

        await using var pipeServer = new NamedPipeServerStream(
            pipeName,
            PipeDirection.In,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);

        var psi = new ProcessStartInfo
        {
            FileName = helperExe,
            Arguments = $"--volume \"{rootPath}\" --pipe \"{pipeName}\"",
            UseShellExecute = true,
            Verb = "runas"
        };

        Process? proc;
        try
        {
            proc = Process.Start(psi);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223 /* ERROR_CANCELLED */)
        {
            throw new UnauthorizedAccessException("A elevação de privilégios (UAC) foi cancelada pelo usuário.", ex);
        }

        if (proc is null)
            throw new InvalidOperationException("Não foi possível iniciar o processo Lookin.MftHelper.");

        using (proc)
        {
            try
            {
                await pipeServer.WaitForConnectionAsync(ct).ConfigureAwait(false);
                var result = ScanResult.ReadFrom(pipeServer);
                await proc.WaitForExitAsync(ct).ConfigureAwait(false);
                return result;
            }
            catch (Exception) when (proc.HasExited && proc.ExitCode != 0)
            {
                throw new InvalidOperationException($"Lookin.MftHelper falhou com código de saída {proc.ExitCode}.");
            }
        }
    }

    private static string FindMftHelperExecutable()
    {
        string baseDir = AppContext.BaseDirectory;
        string candidate = Path.Combine(baseDir, "Lookin.MftHelper.exe");
        if (File.Exists(candidate))
            return candidate;

        // Visual Studio / dotnet run / dev build outputs
        string[] relativePaths =
        [
            Path.Combine(baseDir, "..", "..", "..", "..", "Lookin.MftHelper", "bin", "Release", "net10.0-windows10.0.22621.0", "Lookin.MftHelper.exe"),
            Path.Combine(baseDir, "..", "..", "..", "..", "Lookin.MftHelper", "bin", "Debug", "net10.0-windows10.0.22621.0", "Lookin.MftHelper.exe"),
            Path.Combine(baseDir, "..", "Lookin.MftHelper", "Lookin.MftHelper.exe"),
            Path.Combine(@"C:\lookin\src\Lookin.MftHelper\bin\Release\net10.0-windows10.0.22621.0", "Lookin.MftHelper.exe")
        ];

        foreach (var rel in relativePaths)
        {
            try
            {
                string full = Path.GetFullPath(rel);
                if (File.Exists(full))
                    return full;
            }
            catch
            {
            }
        }

        return candidate;
    }

    private ScanResult ScanDirectMft(string rootPath, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();

        string normalizedRoot = Path.GetFullPath(rootPath.Trim());
        if (!IsVolumeRoot(normalizedRoot))
        {
            var fallback = new FastWin32Scanner();
            return fallback.ScanAsync(normalizedRoot, ScanMode.Win32Fast, progress, ct).GetAwaiter().GetResult();
        }

        var volService = new VolumeDiscoveryService();
        var drives = volService.GetDrivesAsync(ct).GetAwaiter().GetResult();
        var drive = FindDriveForPath(drives, normalizedRoot);

        // If not NTFS, fallback to Win32 scanner
        if (!drive.IsNtfs)
        {
            var fallback = new FastWin32Scanner();
            return fallback.ScanAsync(normalizedRoot, ScanMode.Win32Fast, progress, ct).GetAwaiter().GetResult();
        }

        char driveLetter = char.ToUpperInvariant(drive.DriveLetter[0]);
        string volumeDevicePath = $@"\\.\{driveLetter}:";

        using var hVolume = NativeMethods.CreateFileW(
            volumeDevicePath,
            NativeMethods.GENERIC_READ,
            NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (hVolume.IsInvalid)
        {
            // If cannot open raw volume, fallback safely to Win32 fast scan
            var fallback = new FastWin32Scanner();
            return fallback.ScanAsync(normalizedRoot, ScanMode.Win32Fast, progress, ct).GetAwaiter().GetResult();
        }

        bool controlSuccess = NativeMethods.DeviceIoControl(
            hVolume,
            NativeMethods.FSCTL_GET_NTFS_VOLUME_DATA,
            IntPtr.Zero,
            0,
            out var ntfsData,
            (uint)Marshal.SizeOf<NativeMethods.NTFS_VOLUME_DATA_BUFFER>(),
            out _,
            IntPtr.Zero);

        if (!controlSuccess)
        {
            var fallback = new FastWin32Scanner();
            return fallback.ScanAsync(normalizedRoot, ScanMode.Win32Fast, progress, ct).GetAwaiter().GetResult();
        }

        int bytesPerSector = ntfsData.BytesPerSector > 0 ? ntfsData.BytesPerSector : 512;
        int bytesPerCluster = ntfsData.BytesPerCluster > 0 ? ntfsData.BytesPerCluster : 4096;
        int recordSize = ntfsData.BytesPerFileRecordSegment > 0 ? ntfsData.BytesPerFileRecordSegment : 1024;
        long mftStartOffset = ntfsData.MftStartLcn * bytesPerCluster;

        // 1. Read Record 0 ($MFT) to decode data runs
        byte[] record0 = new byte[recordSize];
        if (!NativeMethods.SetFilePointerEx(hVolume, mftStartOffset, out _, 0) ||
            !NativeMethods.ReadFile(hVolume, record0, (uint)recordSize, out _, IntPtr.Zero))
        {
            var fallback = new FastWin32Scanner();
            return fallback.ScanAsync(normalizedRoot, ScanMode.Win32Fast, progress, ct).GetAwaiter().GetResult();
        }

        NtfsMftRecordParser.ApplyUsaFixup(record0, bytesPerSector);
        var record0Header = NtfsMftRecordParser.ParseFileRecordHeader(record0);
        var record0Attrs = NtfsMftRecordParser.ParseAttributes(record0, record0Header.FirstAttributeOffset);

        var mftDataStream = record0Attrs.DataStreams.FirstOrDefault(d => string.IsNullOrEmpty(d.Name));
        IReadOnlyList<NtfsDataRun> dataRuns = mftDataStream?.DataRuns ?? Array.Empty<NtfsDataRun>();

        if (dataRuns.Count == 0)
        {
            // Simple continuous fallback run if no runs decoded
            long totalMftClusters = (ntfsData.MftValidDataLength + bytesPerCluster - 1) / bytesPerCluster;
            dataRuns = new[] { new NtfsDataRun(ntfsData.MftStartLcn, totalMftClusters, false) };
        }

        // 2. Read and parse MFT records
        var baseRecords = new Dictionary<ulong, RawRecordInfo>();
        var extensionAttributes = new Dictionary<ulong, List<NtfsParsedAttributes>>();

        long cloudPlaceholderBytes = 0;
        ulong currentRecordNumber = 0;

        int bufferClusters = 64; // 256KB buffer
        int bufferBytes = bufferClusters * bytesPerCluster;
        byte[] readBuffer = new byte[bufferBytes];

        foreach (var run in dataRuns)
        {
            ct.ThrowIfCancellationRequested();
            if (run.IsSparse)
            {
                currentRecordNumber += (ulong)(run.ClusterCount * bytesPerCluster / recordSize);
                continue;
            }

            long runByteOffset = run.StartLcn * bytesPerCluster;
            long runByteLength = run.ClusterCount * bytesPerCluster;
            long bytesRemainingInRun = runByteLength;

            while (bytesRemainingInRun > 0)
            {
                ct.ThrowIfCancellationRequested();
                uint toRead = (uint)Math.Min(readBuffer.Length, bytesRemainingInRun);

                if (!NativeMethods.SetFilePointerEx(hVolume, runByteOffset, out _, 0) ||
                    !NativeMethods.ReadFile(hVolume, readBuffer, toRead, out uint bytesRead, IntPtr.Zero) ||
                    bytesRead == 0)
                {
                    break;
                }

                int recordsInBuffer = (int)(bytesRead / recordSize);
                for (int r = 0; r < recordsInBuffer; r++)
                {
                    int recOffset = r * recordSize;
                    var recSpan = readBuffer.AsSpan(recOffset, recordSize);

                    if (recSpan[0] != (byte)'F' || recSpan[1] != (byte)'I' ||
                        recSpan[2] != (byte)'L' || recSpan[3] != (byte)'E')
                    {
                        currentRecordNumber++;
                        continue;
                    }

                    if (!NtfsMftRecordParser.ApplyUsaFixup(recSpan, bytesPerSector))
                    {
                        currentRecordNumber++;
                        continue;
                    }

                    var header = NtfsMftRecordParser.ParseFileRecordHeader(recSpan);
                    if (!header.IsInUse || !header.IsValidFile)
                    {
                        currentRecordNumber++;
                        continue;
                    }

                    ulong thisRecNum = header.RecordNumber > 0 ? header.RecordNumber : currentRecordNumber;
                    var attrs = NtfsMftRecordParser.ParseAttributes(recSpan, header.FirstAttributeOffset);

                    if (header.BaseFileRecordSegment != 0)
                    {
                        // Extension record
                        ulong baseRef = header.BaseFileRecordSegment & 0x0000FFFFFFFFFFFFUL;
                        if (!extensionAttributes.TryGetValue(baseRef, out var extList))
                        {
                            extList = new List<NtfsParsedAttributes>();
                            extensionAttributes[baseRef] = extList;
                        }
                        extList.Add(attrs);
                    }
                    else
                    {
                        // Base record
                        var raw = new RawRecordInfo
                        {
                            RecordNumber = thisRecNum,
                            IsDirectory = header.IsDirectory,
                            Flags = header.IsDirectory ? ScanNodeFlags.IsDirectory : ScanNodeFlags.None
                        };

                        if (attrs.StandardInformation is not null)
                        {
                            raw.CreatedUtcTicks = attrs.StandardInformation.CreatedUtcTicks;
                            raw.ModifiedUtcTicks = attrs.StandardInformation.ModifiedUtcTicks;
                            raw.AccessedUtcTicks = attrs.StandardInformation.AccessedUtcTicks;

                            uint fileAttrs = attrs.StandardInformation.FileAttributes;
                            if ((fileAttrs &
                                 (NativeMethods.FILE_ATTRIBUTE_HIDDEN | NativeMethods.FILE_ATTRIBUTE_SYSTEM)) != 0)
                            {
                                raw.Flags |= ScanNodeFlags.IsHiddenOrSystem;
                            }

                            // Verifica FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS (0x00400000), FILE_ATTRIBUTE_RECALL_ON_OPEN (0x00040000) e FILE_ATTRIBUTE_OFFLINE (0x1000)
                            if ((fileAttrs & (NativeMethods.FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS |
                                              NativeMethods.FILE_ATTRIBUTE_RECALL_ON_OPEN |
                                              NativeMethods.FILE_ATTRIBUTE_OFFLINE)) != 0)
                            {
                                raw.Flags |= ScanNodeFlags.IsCloudPlaceholder;
                            }
                        }

                        // Select preferred file name
                        SelectPreferredFileName(raw, attrs.FileNames);

                        // Select primary unnamed data stream
                        var data = attrs.DataStreams.FirstOrDefault(d => string.IsNullOrEmpty(d.Name));
                        if (data is not null)
                        {
                            raw.SizeOnDisk = data.AllocatedSize;
                            raw.LogicalSize = data.RealSize;
                            if (data.IsCompressed) raw.Flags |= ScanNodeFlags.IsCompressed;
                            if (data.IsSparse) raw.Flags |= ScanNodeFlags.IsSparse;
                        }

                        if (attrs.ReparseInfo is not null)
                        {
                            raw.ReparseTag = attrs.ReparseInfo.ReparseTag;
                            CheckReparseFlags(raw, ref cloudPlaceholderBytes);
                        }

                        if ((raw.Flags & ScanNodeFlags.IsCloudPlaceholder) != 0)
                        {
                            Interlocked.Add(ref cloudPlaceholderBytes, raw.LogicalSize);
                            raw.SizeOnDisk = 0;
                        }

                        baseRecords[thisRecNum] = raw;
                    }

                    currentRecordNumber++;
                }

                runByteOffset += bytesRead;
                bytesRemainingInRun -= bytesRead;
            }
        }

        // 3. Merge extension records into base records
        foreach (var (baseRecNum, extList) in extensionAttributes)
        {
            if (baseRecords.TryGetValue(baseRecNum, out var baseRaw))
            {
                foreach (var ext in extList)
                {
                    if (string.IsNullOrEmpty(baseRaw.Name) && ext.FileNames.Count > 0)
                    {
                        SelectPreferredFileName(baseRaw, ext.FileNames);
                    }

                    if (baseRaw.LogicalSize == 0)
                    {
                        var data = ext.DataStreams.FirstOrDefault(d => string.IsNullOrEmpty(d.Name));
                        if (data is not null)
                        {
                            baseRaw.SizeOnDisk = data.AllocatedSize;
                            baseRaw.LogicalSize = data.RealSize;
                            if (data.IsCompressed) baseRaw.Flags |= ScanNodeFlags.IsCompressed;
                            if (data.IsSparse) baseRaw.Flags |= ScanNodeFlags.IsSparse;

                            if ((baseRaw.Flags & ScanNodeFlags.IsCloudPlaceholder) != 0)
                            {
                                Interlocked.Add(ref cloudPlaceholderBytes, baseRaw.LogicalSize);
                                baseRaw.SizeOnDisk = 0;
                            }
                        }
                    }

                    if (ext.ReparseInfo is not null && baseRaw.ReparseTag == 0)
                    {
                        baseRaw.ReparseTag = ext.ReparseInfo.ReparseTag;
                        CheckReparseFlags(baseRaw, ref cloudPlaceholderBytes);
                    }

                    if (ext.StandardInformation is not null)
                    {
                        uint extAttrs = ext.StandardInformation.FileAttributes;
                        if ((extAttrs & (NativeMethods.FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS |
                                         NativeMethods.FILE_ATTRIBUTE_RECALL_ON_OPEN |
                                         NativeMethods.FILE_ATTRIBUTE_OFFLINE)) != 0)
                        {
                            if ((baseRaw.Flags & ScanNodeFlags.IsCloudPlaceholder) == 0)
                            {
                                baseRaw.Flags |= ScanNodeFlags.IsCloudPlaceholder;
                                Interlocked.Add(ref cloudPlaceholderBytes, baseRaw.LogicalSize);
                            }
                            baseRaw.SizeOnDisk = 0;
                        }
                    }
                }
            }
        }

        // 4. Build hierarchy (Record 5 is NTFS Root)
        const ulong NTFS_ROOT_RECORD = 5;
        var childrenMap = new Dictionary<ulong, List<RawRecordInfo>>();

        foreach (var raw in baseRecords.Values)
        {
            // Skip internal NTFS metadata records 0-15 except root (5)
            if (raw.RecordNumber < 16 && raw.RecordNumber != NTFS_ROOT_RECORD)
                continue;

            raw.Category = CategoryClassifier.Classify(raw.Name, string.Empty);

            if (!childrenMap.TryGetValue(raw.ParentRecordNumber, out var list))
            {
                list = new List<RawRecordInfo>();
                childrenMap[raw.ParentRecordNumber] = list;
            }
            list.Add(raw);
        }

        // 5. Flatten to ScanNode[] array starting with Root (index 0)
        var nodes = FlattenMftTree(NTFS_ROOT_RECORD, normalizedRoot, baseRecords, childrenMap);

        stopwatch.Stop();

        long accountedOnDisk = nodes.Length > 0 ? nodes[0].SizeOnDisk : 0;
        long accountedLogical = nodes.Length > 0 ? nodes[0].LogicalSize : 0;
        long protectedGapBytes = Math.Max(0, drive.UsedBytes - accountedOnDisk);

        VssStorageInfo? vss = null;
        try
        {
            vss = volService.TryGetVssInfoAsync(drive.DriveLetter, ct).GetAwaiter().GetResult();
        }
        catch
        {
        }

        return new ScanResult
        {
            RootPath = normalizedRoot,
            Drive = drive,
            ModeUsed = ScanMode.NtfsMftTurbo,
            ScannedAt = DateTimeOffset.UtcNow,
            Duration = stopwatch.Elapsed,
            AccountedOnDiskBytes = accountedOnDisk,
            AccountedLogicalBytes = accountedLogical,
            CloudPlaceholderBytes = cloudPlaceholderBytes,
            HardlinkSavedBytes = 0,
            ProtectedGapBytes = protectedGapBytes,
            VssInfo = vss,
            InaccessiblePaths = Array.Empty<string>(),
            Nodes = nodes
        };
    }

    private static void SelectPreferredFileName(RawRecordInfo raw, IReadOnlyList<NtfsFileName> names)
    {
        if (names.Count == 0) return;

        // Prefer Win32 (1) and Win32&DOS (3) > POSIX (0) > DOS (2)
        NtfsFileName? best = null;
        int bestScore = -1;

        foreach (var fn in names)
        {
            int score = fn.Namespace switch
            {
                1 => 3, // Win32
                3 => 3, // Win32 & DOS
                0 => 2, // POSIX
                2 => 1, // DOS (8.3)
                _ => 0
            };

            if (score > bestScore)
            {
                bestScore = score;
                best = fn;
            }
        }

        if (best is not null)
        {
            raw.Name = best.Name;
            raw.ParentRecordNumber = best.ParentDirectoryRecordNumber;
            raw.Namespace = best.Namespace;
            if (raw.LogicalSize == 0)
            {
                raw.SizeOnDisk = best.AllocatedSize;
                raw.LogicalSize = best.RealSize;
            }
        }
    }

    private static void CheckReparseFlags(RawRecordInfo raw, ref long cloudPlaceholderBytes)
    {
        uint tag = raw.ReparseTag;
        if (tag == NativeMethods.IO_REPARSE_TAG_FILE_PLACEHOLDER ||
            tag == NativeMethods.IO_REPARSE_TAG_ONEDRIVE ||
            (tag & 0xFFFF0000) == 0x90000000)
        {
            raw.Flags |= ScanNodeFlags.IsCloudPlaceholder;
            Interlocked.Add(ref cloudPlaceholderBytes, raw.LogicalSize);
            raw.SizeOnDisk = 0;
        }
        else if (tag == NativeMethods.IO_REPARSE_TAG_WOF)
        {
            raw.Flags |= ScanNodeFlags.IsCompressed;
        }
        else if (tag == NativeMethods.IO_REPARSE_TAG_MOUNT_POINT ||
                 tag == NativeMethods.IO_REPARSE_TAG_SYMLINK)
        {
            if (raw.IsDirectory)
                raw.Flags |= ScanNodeFlags.IsReparseSkipped;
        }
    }

    private static ScanNode[] FlattenMftTree(
        ulong rootRecordNum,
        string rootPath,
        Dictionary<ulong, RawRecordInfo> baseRecords,
        Dictionary<ulong, List<RawRecordInfo>> childrenMap)
    {
        var rawNodes = new List<RawRecordInfo>();
        var parentIndices = new List<int>();
        var firstChildIndices = new List<int>();
        var nextSiblingIndices = new List<int>();

        // BFS traversal
        var queue = new Queue<(ulong RecordNum, int MyIndex)>();

        // Root entry
        var rootRaw = baseRecords.TryGetValue(rootRecordNum, out var r) ? r : new RawRecordInfo
        {
            RecordNumber = rootRecordNum,
            IsDirectory = true,
            Name = rootPath,
            Flags = ScanNodeFlags.IsDirectory,
            Category = FileCategory.System
        };

        rawNodes.Add(rootRaw);
        parentIndices.Add(-1);
        firstChildIndices.Add(-1);
        nextSiblingIndices.Add(-1);

        queue.Enqueue((rootRecordNum, 0));

        while (queue.Count > 0)
        {
            var (currentRecNum, currentIdx) = queue.Dequeue();

            if (childrenMap.TryGetValue(currentRecNum, out var children) && children.Count > 0)
            {
                int firstChildIdx = rawNodes.Count;
                firstChildIndices[currentIdx] = firstChildIdx;

                for (int i = 0; i < children.Count; i++)
                {
                    var ch = children[i];
                    int childIdx = rawNodes.Count;

                    rawNodes.Add(ch);
                    parentIndices.Add(currentIdx);
                    firstChildIndices.Add(-1);
                    nextSiblingIndices.Add((i + 1 < children.Count) ? childIdx + 1 : -1);

                    if (ch.IsDirectory && (ch.Flags & ScanNodeFlags.IsReparseSkipped) == 0)
                    {
                        queue.Enqueue((ch.RecordNumber, childIdx));
                    }
                }
            }
        }

        var scanNodes = new ScanNode[rawNodes.Count];
        for (int i = 0; i < rawNodes.Count; i++)
        {
            var raw = rawNodes[i];
            scanNodes[i] = new ScanNode
            {
                Name = i == 0 ? rootPath : raw.Name,
                ParentIndex = parentIndices[i],
                FirstChildIndex = firstChildIndices[i],
                NextSiblingIndex = nextSiblingIndices[i],
                SizeOnDisk = raw.SizeOnDisk,
                LogicalSize = raw.LogicalSize,
                CreatedUtcTicks = raw.CreatedUtcTicks,
                ModifiedUtcTicks = raw.ModifiedUtcTicks,
                AccessedUtcTicks = raw.AccessedUtcTicks,
                Category = raw.Category,
                Flags = raw.Flags
            };
        }

        // Bottom-up aggregation pass (Length - 1 down to 1)
        for (int i = scanNodes.Length - 1; i >= 1; i--)
        {
            int p = scanNodes[i].ParentIndex;
            if (p >= 0)
            {
                scanNodes[p].SizeOnDisk += scanNodes[i].SizeOnDisk;
                scanNodes[p].LogicalSize += scanNodes[i].LogicalSize;

                if (scanNodes[i].IsDirectory)
                {
                    scanNodes[p].FolderCount += 1 + scanNodes[i].FolderCount;
                    scanNodes[p].FileCount += scanNodes[i].FileCount;
                }
                else
                {
                    scanNodes[p].FileCount += 1;
                }
            }
        }

        return scanNodes;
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

    private static bool IsVolumeRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            string full = Path.GetFullPath(path.Trim());
            string? root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root))
                return false;

            return string.Equals(full.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
