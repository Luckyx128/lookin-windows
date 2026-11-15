using Lookin.Core.Models;

namespace Lookin.Core.Models;

/// <summary>
/// Armazena o resultado completo de uma varredura em um array compacto de <see cref="ScanNode"/>,
/// evitando milhões de alocações no heap e mantendo navegação/treemap instantâneos.
/// </summary>
public sealed class ScanResult
{
    public required string RootPath { get; init; }
    public required DriveOverview Drive { get; init; }
    public required ScanMode ModeUsed { get; init; }
    public required DateTimeOffset ScannedAt { get; init; }
    public required TimeSpan Duration { get; init; }
    public required long AccountedOnDiskBytes { get; init; }
    public required long AccountedLogicalBytes { get; init; }
    public required long CloudPlaceholderBytes { get; init; }
    public required long HardlinkSavedBytes { get; init; }
    public required long ProtectedGapBytes { get; init; }
    public VssStorageInfo? VssInfo { get; init; }
    public IReadOnlyList<string> InaccessiblePaths { get; init; } = Array.Empty<string>();
    public required ScanNode[] Nodes { get; init; }

    public int RootIndex => 0;
    public int NodeCount => Nodes.Length;

    public ref readonly ScanNode GetNode(int index) => ref Nodes[index];

    public List<int> GetChildren(int parentIndex, bool sortBySizeDesc = true)
    {
        var list = new List<int>();
        if ((uint)parentIndex >= (uint)Nodes.Length)
            return list;

        int child = Nodes[parentIndex].FirstChildIndex;
        while (child >= 0)
        {
            list.Add(child);
            child = Nodes[child].NextSiblingIndex;
        }

        if (sortBySizeDesc && list.Count > 1)
        {
            list.Sort((a, b) =>
            {
                int cmp = Nodes[b].SizeOnDisk.CompareTo(Nodes[a].SizeOnDisk);
                return cmp != 0 ? cmp : string.Compare(Nodes[a].Name, Nodes[b].Name, StringComparison.OrdinalIgnoreCase);
            });
        }

        return list;
    }

    public string GetFullPath(int nodeIndex)
    {
        if ((uint)nodeIndex >= (uint)Nodes.Length)
            return RootPath;

        if (nodeIndex == 0)
            return RootPath;

        var segments = new Stack<string>();
        int cur = nodeIndex;
        while (cur > 0 && (uint)cur < (uint)Nodes.Length)
        {
            segments.Push(Nodes[cur].Name);
            cur = Nodes[cur].ParentIndex;
        }

        string baseRoot = RootPath.TrimEnd('\\');
        return baseRoot.Length == 2 && baseRoot[1] == ':'
            ? baseRoot + "\\" + string.Join("\\", segments)
            : Path.Combine(new[] { RootPath }.Concat(segments).ToArray());
    }

    public int? FindNodeByPath(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return null;

        string normalizedTarget = fullPath.TrimEnd('\\');
        string normalizedRoot = RootPath.TrimEnd('\\');
        if (string.Equals(normalizedTarget, normalizedRoot, StringComparison.OrdinalIgnoreCase))
            return 0;

        if (!normalizedTarget.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            return null;

        string relative = normalizedTarget[normalizedRoot.Length..].TrimStart('\\');
        if (string.IsNullOrEmpty(relative))
            return 0;

        string[] parts = relative.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        int current = 0;
        foreach (string part in parts)
        {
            int child = Nodes[current].FirstChildIndex;
            int found = -1;
            while (child >= 0)
            {
                if (string.Equals(Nodes[child].Name, part, StringComparison.OrdinalIgnoreCase))
                {
                    found = child;
                    break;
                }
                child = Nodes[child].NextSiblingIndex;
            }
            if (found < 0)
                return null;
            current = found;
        }

        return current;
    }

    public List<int> GetTopLargestFiles(int maxCount = 200, int? underDirectoryIndex = null)
    {
        var pq = new PriorityQueue<int, long>();
        for (int i = 1; i < Nodes.Length; i++)
        {
            if (Nodes[i].IsDirectory)
                continue;
            if (underDirectoryIndex.HasValue && !IsDescendantOf(i, underDirectoryIndex.Value))
                continue;

            long size = Nodes[i].SizeOnDisk;
            if (pq.Count < maxCount)
            {
                pq.Enqueue(i, size);
            }
            else if (pq.TryPeek(out _, out long smallest) && size > smallest)
            {
                pq.DequeueEnqueue(i, size);
            }
        }

        var result = new List<int>(pq.Count);
        while (pq.Count > 0)
            result.Add(pq.Dequeue());
        result.Reverse();
        return result;
    }

    public List<int> GetOldFiles(TimeSpan minAge, long minSizeBytes = 0, int? underDirectoryIndex = null, int maxCount = 500)
    {
        long cutoffTicks = DateTimeOffset.UtcNow.Subtract(minAge).UtcTicks;
        var matches = new List<int>();
        for (int i = 1; i < Nodes.Length; i++)
        {
            ref readonly var node = ref Nodes[i];
            if (node.IsDirectory) continue;
            if (node.SizeOnDisk < minSizeBytes) continue;
            long lastTouch = Math.Max(node.ModifiedUtcTicks, node.AccessedUtcTicks);
            if (lastTouch > cutoffTicks) continue;
            if (underDirectoryIndex.HasValue && !IsDescendantOf(i, underDirectoryIndex.Value))
                continue;
            matches.Add(i);
        }

        matches.Sort((a, b) => Nodes[b].SizeOnDisk.CompareTo(Nodes[a].SizeOnDisk));
        if (matches.Count > maxCount)
            matches.RemoveRange(maxCount, matches.Count - maxCount);
        return matches;
    }

    public List<int> Search(string query, int maxResults = 500, int? underDirectoryIndex = null)
    {
        var results = new List<int>();
        if (string.IsNullOrWhiteSpace(query))
            return results;

        for (int i = 1; i < Nodes.Length; i++)
        {
            if (!Nodes[i].Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;
            if (underDirectoryIndex.HasValue && !IsDescendantOf(i, underDirectoryIndex.Value))
                continue;
            results.Add(i);
        }

        results.Sort((a, b) => Nodes[b].SizeOnDisk.CompareTo(Nodes[a].SizeOnDisk));
        if (results.Count > maxResults)
            results.RemoveRange(maxResults, results.Count - maxResults);
        return results;
    }

    public Dictionary<FileCategory, CategorySummary> GetCategoryBreakdown(int? underDirectoryIndex = null)
    {
        var totals = new Dictionary<FileCategory, (long OnDisk, long Logical, int Count)>();
        for (int i = 1; i < Nodes.Length; i++)
        {
            ref readonly var node = ref Nodes[i];
            if (node.IsDirectory) continue;
            if (underDirectoryIndex.HasValue && !IsDescendantOf(i, underDirectoryIndex.Value))
                continue;

            totals.TryGetValue(node.Category, out var acc);
            totals[node.Category] = (acc.OnDisk + node.SizeOnDisk, acc.Logical + node.LogicalSize, acc.Count + 1);
        }

        var result = new Dictionary<FileCategory, CategorySummary>(totals.Count);
        foreach (var (cat, acc) in totals)
        {
            var meta = CategoryClassifier.GetMetadata(cat);
            result[cat] = new CategorySummary(cat, meta.DisplayName, meta.ColorHex, acc.OnDisk, acc.Logical, acc.Count);
        }
        return result;
    }

    public List<FolderSummary> GetTopFolders(int maxCount = 50, int minDepth = 1, int maxDepth = 3)
    {
        var folders = new List<FolderSummary>();
        if (Nodes.Length == 0) return folders;

        var queue = new Queue<(int Index, int Depth)>();
        queue.Enqueue((0, 0));

        while (queue.Count > 0)
        {
            var (idx, depth) = queue.Dequeue();
            if (depth >= minDepth && depth <= maxDepth && idx != 0)
            {
                ref readonly var node = ref Nodes[idx];
                folders.Add(new FolderSummary(
                    idx,
                    GetFullPath(idx),
                    node.Name,
                    node.SizeOnDisk,
                    node.LogicalSize,
                    node.FileCount,
                    node.FolderCount,
                    new DateTimeOffset(node.ModifiedUtcTicks, TimeSpan.Zero).ToLocalTime()));
            }

            if (depth >= maxDepth) continue;

            int child = Nodes[idx].FirstChildIndex;
            while (child >= 0)
            {
                if (Nodes[child].IsDirectory)
                    queue.Enqueue((child, depth + 1));
                child = Nodes[child].NextSiblingIndex;
            }
        }

        folders.Sort((a, b) => b.SizeOnDisk.CompareTo(a.SizeOnDisk));
        if (folders.Count > maxCount)
            folders.RemoveRange(maxCount, folders.Count - maxCount);
        return folders;
    }

    public bool IsDescendantOf(int nodeIndex, int ancestorIndex)
    {
        if (ancestorIndex == 0) return nodeIndex >= 0 && nodeIndex < Nodes.Length;
        int cur = nodeIndex;
        while (cur > 0)
        {
            if (cur == ancestorIndex) return true;
            cur = Nodes[cur].ParentIndex;
        }
        return cur == ancestorIndex;
    }

    public void WriteTo(Stream stream)
    {
        using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write(1); // format version
        writer.Write(RootPath);
        writer.Write((byte)ModeUsed);
        writer.Write(ScannedAt.UtcTicks);
        writer.Write(Duration.Ticks);
        writer.Write(AccountedOnDiskBytes);
        writer.Write(AccountedLogicalBytes);
        writer.Write(CloudPlaceholderBytes);
        writer.Write(HardlinkSavedBytes);
        writer.Write(ProtectedGapBytes);

        writer.Write(Drive.DriveLetter);
        writer.Write(Drive.RootPath);
        writer.Write(Drive.VolumeLabel);
        writer.Write(Drive.FileSystem);
        writer.Write((int)Drive.DriveType);
        writer.Write(Drive.TotalBytes);
        writer.Write(Drive.FreeBytes);
        writer.Write(Drive.UsedBytes);
        writer.Write(Drive.IsNtfs);
        writer.Write(Drive.IsReady);
        writer.Write(Drive.MediaType);
        writer.Write(Drive.ModelName);
        writer.Write(Drive.ShadowStorageUsedBytes);
        writer.Write(Drive.ShadowStorageAllocatedBytes);

        writer.Write(VssInfo is not null);
        if (VssInfo is not null)
        {
            writer.Write(VssInfo.VolumePath);
            writer.Write(VssInfo.UsedBytes);
            writer.Write(VssInfo.AllocatedBytes);
            writer.Write(VssInfo.MaxBytes);
            writer.Write(VssInfo.ShadowCopyCount);
        }

        writer.Write(InaccessiblePaths.Count);
        foreach (string p in InaccessiblePaths)
            writer.Write(p);

        writer.Write(Nodes.Length);
        for (int i = 0; i < Nodes.Length; i++)
        {
            ref readonly var n = ref Nodes[i];
            writer.Write(n.Name ?? string.Empty);
            writer.Write(n.ParentIndex);
            writer.Write(n.FirstChildIndex);
            writer.Write(n.NextSiblingIndex);
            writer.Write(n.SizeOnDisk);
            writer.Write(n.LogicalSize);
            writer.Write(n.CreatedUtcTicks);
            writer.Write(n.ModifiedUtcTicks);
            writer.Write(n.AccessedUtcTicks);
            writer.Write(n.FileCount);
            writer.Write(n.FolderCount);
            writer.Write((byte)n.Category);
            writer.Write((ushort)n.Flags);
        }
    }

    public static ScanResult ReadFrom(Stream stream)
    {
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        int version = reader.ReadInt32();
        if (version != 1)
            throw new InvalidDataException($"Versão de snapshot não suportada: {version}");

        string rootPath = reader.ReadString();
        var modeUsed = (ScanMode)reader.ReadByte();
        var scannedAt = new DateTimeOffset(reader.ReadInt64(), TimeSpan.Zero);
        var duration = TimeSpan.FromTicks(reader.ReadInt64());
        long accountedOnDisk = reader.ReadInt64();
        long accountedLogical = reader.ReadInt64();
        long cloudBytes = reader.ReadInt64();
        long hardlinkSaved = reader.ReadInt64();
        long protectedGap = reader.ReadInt64();

        var drive = new DriveOverview(
            reader.ReadString(),
            reader.ReadString(),
            reader.ReadString(),
            reader.ReadString(),
            (DriveType)reader.ReadInt32(),
            reader.ReadInt64(),
            reader.ReadInt64(),
            reader.ReadInt64(),
            reader.ReadBoolean(),
            reader.ReadBoolean(),
            reader.ReadString(),
            reader.ReadString(),
            reader.ReadInt64(),
            reader.ReadInt64());

        VssStorageInfo? vssInfo = null;
        if (reader.ReadBoolean())
        {
            vssInfo = new VssStorageInfo(
                reader.ReadString(),
                reader.ReadInt64(),
                reader.ReadInt64(),
                reader.ReadInt64(),
                reader.ReadInt32());
        }

        int inaccessibleCount = reader.ReadInt32();
        var inaccessible = new List<string>(inaccessibleCount);
        for (int i = 0; i < inaccessibleCount; i++)
            inaccessible.Add(reader.ReadString());

        int count = reader.ReadInt32();
        var nodes = new ScanNode[count];
        for (int i = 0; i < count; i++)
        {
            nodes[i] = new ScanNode
            {
                Name = reader.ReadString(),
                ParentIndex = reader.ReadInt32(),
                FirstChildIndex = reader.ReadInt32(),
                NextSiblingIndex = reader.ReadInt32(),
                SizeOnDisk = reader.ReadInt64(),
                LogicalSize = reader.ReadInt64(),
                CreatedUtcTicks = reader.ReadInt64(),
                ModifiedUtcTicks = reader.ReadInt64(),
                AccessedUtcTicks = reader.ReadInt64(),
                FileCount = reader.ReadInt32(),
                FolderCount = reader.ReadInt32(),
                Category = (FileCategory)reader.ReadByte(),
                Flags = (ScanNodeFlags)reader.ReadUInt16()
            };
        }

        return new ScanResult
        {
            RootPath = rootPath,
            Drive = drive,
            ModeUsed = modeUsed,
            ScannedAt = scannedAt,
            Duration = duration,
            AccountedOnDiskBytes = accountedOnDisk,
            AccountedLogicalBytes = accountedLogical,
            CloudPlaceholderBytes = cloudBytes,
            HardlinkSavedBytes = hardlinkSaved,
            ProtectedGapBytes = protectedGap,
            VssInfo = vssInfo,
            InaccessiblePaths = inaccessible,
            Nodes = nodes
        };
    }
}
