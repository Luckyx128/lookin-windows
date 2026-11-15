using System.Diagnostics;
using Lookin.Cleanup.Contracts;
using Lookin.Cleanup.Services;
using Lookin.Core.Models;
using Lookin.Core.Safety;
using Lookin.Core.Scanning;
using Lookin.Monitor.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Lookin.Tests;

public class CleanupAndDuplicatesTests
{
    #region 1. SpaceHogDetector Duplicate Detection Tests

    [Fact]
    public async Task SpaceHogDetector_FindLargeDuplicates_IdentifiesDuplicatesAndWastedBytes()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"Lookin_Dup_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            // 1. Two identical duplicate files: 512 bytes with 0xAA
            string dup1 = Path.Combine(tempDir, "dup1.bin");
            string dup2 = Path.Combine(tempDir, "dup2.bin");
            byte[] patternA = new byte[512];
            Array.Fill(patternA, (byte)0xAA);
            await File.WriteAllBytesAsync(dup1, patternA);
            await File.WriteAllBytesAsync(dup2, patternA);

            // 2. Same size (512 bytes) but DIFFERENT content (0xBB) -> Must NOT be grouped with A
            string diffContent = Path.Combine(tempDir, "diff.bin");
            byte[] patternB = new byte[512];
            Array.Fill(patternB, (byte)0xBB);
            await File.WriteAllBytesAsync(diffContent, patternB);

            // 3. Unique file (1024 bytes) -> Must NOT be in any group
            string unique = Path.Combine(tempDir, "unique.bin");
            byte[] patternC = new byte[1024];
            Array.Fill(patternC, (byte)0xCC);
            await File.WriteAllBytesAsync(unique, patternC);

            // Scan directory to get real ScanResult with correct nodes
            var scanner = new FastWin32Scanner();
            var scanResult = await scanner.ScanAsync(tempDir, ScanMode.Win32Fast);

            // Run FindLargeDuplicatesAsync with small minFileSizeBytes (100 bytes)
            var detector = new SpaceHogDetector();
            var groups = await detector.FindLargeDuplicatesAsync(
                new[] { scanResult },
                minFileSizeBytes: 100,
                maxGroups: 50);

            Assert.NotNull(groups);
            Assert.Single(groups);

            var group = groups[0];
            Assert.Equal(512, group.FileSizeBytes);
            Assert.Equal(2, group.FilePaths.Count);
            Assert.Equal(512, group.WastedBytes); // 512 * (2 - 1)

            var normalizedPaths = group.FilePaths.Select(p => Path.GetFullPath(p).ToLowerInvariant()).ToList();
            Assert.Contains(Path.GetFullPath(dup1).ToLowerInvariant(), normalizedPaths);
            Assert.Contains(Path.GetFullPath(dup2).ToLowerInvariant(), normalizedPaths);
            Assert.DoesNotContain(Path.GetFullPath(diffContent).ToLowerInvariant(), normalizedPaths);
            Assert.DoesNotContain(Path.GetFullPath(unique).ToLowerInvariant(), normalizedPaths);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try
                {
                    Directory.Delete(tempDir, recursive: true);
                }
                catch { }
            }
        }
    }

    #endregion

    #region 2. SafeCleanerService Deletion and Safety Tests

    [Fact]
    public async Task SafeCleanerService_DeletePaths_BlocksCriticalPathViaPathSafetyGuard()
    {
        var safetyGuard = new PathSafetyGuard();
        var cleaner = new SafeCleanerService(safetyGuard);

        // Attempt to delete C:\Windows\System32
        string criticalPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32");
        var result = await cleaner.DeletePathsAsync(new[] { criticalPath }, moveToRecycleBin: false);

        Assert.Equal(0, result.DeletedCount);
        Assert.Equal(1, result.FailedCount);
        Assert.Single(result.Errors);
        Assert.Contains("PathSafetyGuard", result.Errors[0]);
    }

    [Fact]
    public async Task SafeCleanerService_DeletePaths_DeletesSafeTempFileAndRecordsInDatabase()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"lookin_clean_db_{Guid.NewGuid():N}.db");
        using var db = new LookinDatabase(dbPath);
        await db.InitializeAsync();

        string tempSafeFile = Path.Combine(Path.GetTempPath(), $"lookin_safe_file_{Guid.NewGuid():N}.tmp");
        byte[] testBytes = new byte[2048]; // 2 KB
        await File.WriteAllBytesAsync(tempSafeFile, testBytes);

        try
        {
            Assert.True(File.Exists(tempSafeFile));

            var safetyGuard = new PathSafetyGuard();
            var cleaner = new SafeCleanerService(safetyGuard, db);

            var result = await cleaner.DeletePathsAsync(new[] { tempSafeFile }, moveToRecycleBin: false);

            Assert.Equal(1, result.DeletedCount);
            Assert.Equal(0, result.FailedCount);
            Assert.Equal(2048, result.FreedBytes);
            Assert.False(File.Exists(tempSafeFile), "Permanent deletion should remove the temporary file from disk.");

            // Verify freed space registered in LookinDatabase
            long totalFreed = await db.GetTotalFreedSpaceAsync();
            Assert.Equal(2048, totalFreed);
        }
        finally
        {
            if (File.Exists(tempSafeFile))
            {
                try { File.Delete(tempSafeFile); } catch { }
            }

            db.Dispose();
            SqliteConnection.ClearAllPools();
            TryDeleteFile(dbPath);
            TryDeleteFile(dbPath + "-wal");
            TryDeleteFile(dbPath + "-shm");
        }
    }

    [Fact]
    public async Task SafeCleanerService_DeletePaths_DeletesJunctionWithoutDeletingTargetFiles()
    {
        string targetDir = Path.Combine(Path.GetTempPath(), $"lookin_junc_target_{Guid.NewGuid():N}");
        string junctionDir = Path.Combine(Path.GetTempPath(), $"lookin_junc_link_{Guid.NewGuid():N}");

        Directory.CreateDirectory(targetDir);
        string targetFile = Path.Combine(targetDir, "important_target_document.txt");
        const string fileContent = "This file must remain untouched when junction link is deleted.";
        await File.WriteAllTextAsync(targetFile, fileContent);

        bool junctionCreated = false;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{junctionDir}\" \"{targetDir}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p != null)
            {
                await p.WaitForExitAsync();
                junctionCreated = p.ExitCode == 0 && Directory.Exists(junctionDir);
            }
        }
        catch
        {
            junctionCreated = false;
        }

        try
        {
            if (!junctionCreated)
            {
                // In environments without NTFS junction creation, pass safely
                return;
            }

            Assert.True(Directory.Exists(junctionDir));
            Assert.True(Directory.Exists(targetDir));
            Assert.True(File.Exists(targetFile));

            var safetyGuard = new PathSafetyGuard();
            var cleaner = new SafeCleanerService(safetyGuard);

            // Delete junction link permanently
            var result = await cleaner.DeletePathsAsync(new[] { junctionDir }, moveToRecycleBin: false);

            Assert.Equal(1, result.DeletedCount);
            Assert.Equal(0, result.FailedCount);

            // The junction itself must be deleted
            Assert.False(Directory.Exists(junctionDir), "Junction link directory should be deleted.");

            // The target directory and its contents MUST remain 100% intact!
            Assert.True(Directory.Exists(targetDir), "Target directory must NOT be deleted when removing a junction!");
            Assert.True(File.Exists(targetFile), "Target file must NOT be deleted when removing a junction!");
            string currentContent = await File.ReadAllTextAsync(targetFile);
            Assert.Equal(fileContent, currentContent);
        }
        finally
        {
            if (Directory.Exists(junctionDir))
            {
                try { Directory.Delete(junctionDir, recursive: false); } catch { }
            }

            if (Directory.Exists(targetDir))
            {
                try { Directory.Delete(targetDir, recursive: true); } catch { }
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    #endregion
}
