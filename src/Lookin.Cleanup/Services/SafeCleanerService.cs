using System.Runtime.InteropServices;
using Lookin.Cleanup.Contracts;
using Lookin.Core.Interfaces;
using Lookin.Monitor.Contracts;

namespace Lookin.Cleanup.Services;

public sealed class SafeCleanerService : ISafeCleanerService
{
    private readonly IPathSafetyGuard _safetyGuard;
    private readonly ILookinDatabase? _db;

    public SafeCleanerService(IPathSafetyGuard safetyGuard, ILookinDatabase? db = null)
    {
        _safetyGuard = safetyGuard ?? throw new ArgumentNullException(nameof(safetyGuard));
        _db = db;
    }

    public async Task<CleanupExecutionResult> DeletePathsAsync(
        IEnumerable<string> paths,
        bool moveToRecycleBin = true,
        CancellationToken ct = default)
    {
        int deletedCount = 0;
        int failedCount = 0;
        long totalFreedBytes = 0;
        var errors = new List<string>();

        foreach (string rawPath in paths)
        {
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(rawPath))
                continue;

            string fullPath = Path.GetFullPath(rawPath).TrimEnd('\\');

            // 1. Safety validation via IPathSafetyGuard
            if (!_safetyGuard.IsDeletionAllowed(fullPath))
            {
                var safety = _safetyGuard.EvaluatePath(fullPath);
                errors.Add($"Exclusão bloqueada pelo PathSafetyGuard: \"{fullPath}\" ({safety.Reason})");
                failedCount++;
                continue;
            }

            // 2. Existence check
            bool isFile = File.Exists(fullPath);
            bool isDir = !isFile && Directory.Exists(fullPath);

            if (!isFile && !isDir)
            {
                errors.Add($"Caminho não encontrado para exclusão: \"{fullPath}\"");
                failedCount++;
                continue;
            }

            // 3. Measure size before deletion
            long size = MeasurePathSize(fullPath, isFile);

            // 4. Perform deletion
            bool success = false;
            try
            {
                int hr = ShellDelete(fullPath, moveToRecycleBin);
                if (hr == 0)
                {
                    success = true;
                }
                else
                {
                    // If permanent deletion via shell failed, fallback to standard .NET delete
                    if (!moveToRecycleBin)
                    {
                        if (isFile)
                        {
                            File.Delete(fullPath);
                            success = true;
                        }
                        else
                        {
                            bool isReparse = (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0;
                            Directory.Delete(fullPath, recursive: !isReparse);
                            success = true;
                        }
                    }
                    else
                    {
                        errors.Add($"Falha ao enviar para Lixeira \"{fullPath}\": código Win32 {hr}");
                    }
                }
            }
            catch (Exception ex)
            {
                errors.Add($"Erro ao excluir \"{fullPath}\": {ex.Message}");
            }

            if (success)
            {
                deletedCount++;
                totalFreedBytes += size;
            }
            else
            {
                failedCount++;
            }
        }

        // 5. Register freed space in database if configured
        if (totalFreedBytes > 0 && _db != null)
        {
            try
            {
                string desc = moveToRecycleBin
                    ? $"Movidos para Lixeira ({deletedCount} itens)"
                    : $"Exclusão permanente ({deletedCount} itens)";
                await _db.RecordFreedSpaceAsync(totalFreedBytes, desc, ct).ConfigureAwait(false);
            }
            catch
            {
                // Non-critical if recording fails
            }
        }

        return new CleanupExecutionResult(deletedCount, failedCount, totalFreedBytes, errors);
    }

    public async Task<CleanupExecutionResult> EmptyRecycleBinAsync(
        string? driveLetter = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        string? rootPath = null;
        if (!string.IsNullOrWhiteSpace(driveLetter))
        {
            string clean = driveLetter.Trim().TrimEnd('\\');
            rootPath = clean.Length == 1 ? clean + @":\" : (clean.EndsWith(':') ? clean + @"\" : clean);
        }

        // Query Recycle Bin size and item count first
        long bytesToFree = 0;
        int itemsToFree = 0;
        try
        {
            var rbInfo = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
            int qhr = SHQueryRecycleBinW(rootPath, ref rbInfo);
            if (qhr == 0)
            {
                bytesToFree = Math.Max(0, rbInfo.i64Size);
                itemsToFree = (int)Math.Clamp(rbInfo.i64NumItems, 0, int.MaxValue);
            }
        }
        catch
        {
            // Ignore query failure
        }

        // Empty Recycle Bin
        const uint flags = SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND;
        int hr = SHEmptyRecycleBinW(IntPtr.Zero, rootPath, flags);

        // hr == 0 is S_OK
        // In some Windows versions, emptying an already empty recycle bin returns non-zero (e.g. 0x80004005 E_FAIL or 0x80070002)
        bool success = hr == 0 || (itemsToFree == 0 && (hr == unchecked((int)0x80004005) || hr == unchecked((int)0x80070002)));

        if (success)
        {
            if (bytesToFree > 0 && _db != null)
            {
                try
                {
                    string target = string.IsNullOrWhiteSpace(driveLetter) ? "todos os discos" : driveLetter;
                    await _db.RecordFreedSpaceAsync(bytesToFree, $"Lixeira esvaziada ({target})", ct).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore recording errors
                }
            }

            return new CleanupExecutionResult(itemsToFree, 0, bytesToFree, Array.Empty<string>());
        }

        return new CleanupExecutionResult(0, Math.Max(1, itemsToFree), 0, new[]
        {
            $"Falha ao esvaziar a Lixeira (código HRESULT 0x{hr:X8})"
        });
    }

    private static int ShellDelete(string path, bool moveToRecycleBin)
    {
        ushort flags = FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT;
        if (moveToRecycleBin)
        {
            flags |= FOF_ALLOWUNDO;
        }

        var shf = new SHFILEOPSTRUCT
        {
            hwnd = IntPtr.Zero,
            wFunc = FO_DELETE,
            pFrom = path + "\0\0",
            pTo = null,
            fFlags = flags,
            fAnyOperationsAborted = false,
            hNameMappings = IntPtr.Zero,
            lpszProgressTitle = null
        };

        int ret = SHFileOperationW(ref shf);
        if (ret != 0 || shf.fAnyOperationsAborted)
        {
            return ret != 0 ? ret : -1;
        }

        return 0;
    }

    private static long MeasurePathSize(string path, bool isFile)
    {
        try
        {
            if (isFile)
            {
                return new FileInfo(path).Length;
            }

            long total = 0;
            var queue = new Queue<string>();
            queue.Enqueue(path);

            while (queue.Count > 0)
            {
                string cur = queue.Dequeue();
                try
                {
                    var di = new DirectoryInfo(cur);
                    if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;

                    foreach (var sub in di.EnumerateDirectories())
                    {
                        if ((sub.Attributes & FileAttributes.ReparsePoint) == 0)
                            queue.Enqueue(sub.FullName);
                    }

                    foreach (var file in di.EnumerateFiles())
                    {
                        if ((file.Attributes & FileAttributes.ReparsePoint) == 0)
                            total += file.Length;
                    }
                }
                catch
                {
                    // Skip inaccessible entries
                }
            }

            return total;
        }
        catch
        {
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszProgressTitle;
    }

    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCT lpFileOp);

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string? pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    private const uint SHERB_NOCONFIRMATION = 0x00000001;
    private const uint SHERB_NOPROGRESSUI = 0x00000002;
    private const uint SHERB_NOSOUND = 0x00000004;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? pszRootPath, uint dwFlags);
}
