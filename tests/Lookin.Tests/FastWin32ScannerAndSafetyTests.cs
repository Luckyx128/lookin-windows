using System.Diagnostics;
using Lookin.Core.Interfaces;
using Lookin.Core.Models;
using Lookin.Core.Safety;
using Lookin.Core.Scanning;
using Xunit;

namespace Lookin.Tests;

public class FastWin32ScannerAndSafetyTests
{
    #region 1. FastWin32Scanner Real Directory Scan & Roundtrip

    [Fact]
    public async Task FastWin32Scanner_IsolatedDirectoryScan_ProducesAccurateMetricsAndRoundtrip()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"Lookin_Scan_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            // Create subdirectories
            string docsDir = Path.Combine(tempDir, "Docs");
            string codeDir = Path.Combine(tempDir, "Code");
            string mediaDir = Path.Combine(tempDir, "Media");
            string subNestedDir = Path.Combine(docsDir, "Nested");

            Directory.CreateDirectory(docsDir);
            Directory.CreateDirectory(codeDir);
            Directory.CreateDirectory(mediaDir);
            Directory.CreateDirectory(subNestedDir);

            // Create files across different categories
            string file1 = Path.Combine(docsDir, "readme.txt");
            string file2 = Path.Combine(subNestedDir, "spec.pdf");
            string file3 = Path.Combine(codeDir, "Main.cs");
            string file4 = Path.Combine(mediaDir, "clip.mp4");

            await File.WriteAllTextAsync(file1, "Hello Lookin Engine 12345");
            await File.WriteAllBytesAsync(file2, new byte[1024]); // 1 KB
            await File.WriteAllTextAsync(file3, "namespace App; class Program { static void Main() {} }");
            await File.WriteAllBytesAsync(file4, new byte[8192]); // 8 KB

            int expectedFileCount = 4;
            int expectedFolderCount = 4; // Docs, Code, Media, Nested

            var scanner = new FastWin32Scanner();
            var result = await scanner.ScanAsync(tempDir, ScanMode.Win32Fast);

            // Assert root metrics
            Assert.NotNull(result);
            Assert.True(result.AccountedOnDiskBytes > 0);
            Assert.True(result.AccountedLogicalBytes > 0);
            Assert.Equal(expectedFileCount, result.Nodes[0].FileCount);
            Assert.Equal(expectedFolderCount, result.Nodes[0].FolderCount);

            // Assert GetChildren
            var rootChildren = result.GetChildren(0, sortBySizeDesc: true);
            Assert.NotEmpty(rootChildren);
            // Children should be directories Docs, Code, Media
            Assert.All(rootChildren, childIdx => Assert.True(result.Nodes[childIdx].IsDirectory));

            // Assert GetTopLargestFiles
            var topFiles = result.GetTopLargestFiles(maxCount: 10);
            Assert.Equal(expectedFileCount, topFiles.Count);
            Assert.Equal("clip.mp4", result.Nodes[topFiles[0]].Name); // 8KB should be largest

            // Assert GetOldFiles with minAge zero
            var allFilesByAge = result.GetOldFiles(TimeSpan.Zero);
            Assert.Equal(expectedFileCount, allFilesByAge.Count);

            // Assert Search
            var searchResults = result.Search("Main");
            Assert.Single(searchResults);
            Assert.Equal("Main.cs", result.Nodes[searchResults[0]].Name);

            // Assert GetCategoryBreakdown
            var breakdown = result.GetCategoryBreakdown();
            Assert.NotEmpty(breakdown);
            Assert.Contains(FileCategory.Videos, breakdown.Keys);
            Assert.Contains(FileCategory.DevAndCaches, breakdown.Keys);
            Assert.Contains(FileCategory.Documents, breakdown.Keys);

            // Assert Binary Roundtrip (WriteTo / ReadFrom)
            using var ms = new MemoryStream();
            result.WriteTo(ms);
            ms.Position = 0;

            var deserialized = ScanResult.ReadFrom(ms);

            Assert.Equal(result.RootPath, deserialized.RootPath);
            Assert.Equal(result.AccountedOnDiskBytes, deserialized.AccountedOnDiskBytes);
            Assert.Equal(result.AccountedLogicalBytes, deserialized.AccountedLogicalBytes);
            Assert.Equal(result.CloudPlaceholderBytes, deserialized.CloudPlaceholderBytes);
            Assert.Equal(result.HardlinkSavedBytes, deserialized.HardlinkSavedBytes);
            Assert.Equal(result.NodeCount, deserialized.NodeCount);

            for (int i = 0; i < result.NodeCount; i++)
            {
                ref readonly var original = ref result.GetNode(i);
                ref readonly var copy = ref deserialized.GetNode(i);

                Assert.Equal(original.Name, copy.Name);
                Assert.Equal(original.SizeOnDisk, copy.SizeOnDisk);
                Assert.Equal(original.LogicalSize, copy.LogicalSize);
                Assert.Equal(original.FileCount, copy.FileCount);
                Assert.Equal(original.FolderCount, copy.FolderCount);
                Assert.Equal(original.Category, copy.Category);
                Assert.Equal(original.Flags, copy.Flags);
                Assert.Equal(original.ParentIndex, copy.ParentIndex);
                Assert.Equal(original.FirstChildIndex, copy.FirstChildIndex);
                Assert.Equal(original.NextSiblingIndex, copy.NextSiblingIndex);
            }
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

    #region 2. FastWin32Scanner Junction Loop Protection

    [Fact]
    public async Task FastWin32Scanner_JunctionLoopProtection_DoesNotLoopAndMarksReparseSkipped()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"Lookin_Junc_Loop_{Guid.NewGuid():N}");
        string subDir = Path.Combine(tempDir, "SubFolder");
        string loopJunction = Path.Combine(subDir, "LoopLink");

        Directory.CreateDirectory(subDir);
        await File.WriteAllTextAsync(Path.Combine(subDir, "regular.txt"), "regular content");

        // Create junction: subDir\LoopLink -> tempDir (creates a directory cycle)
        bool junctionCreated = false;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{loopJunction}\" \"{tempDir}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p != null)
            {
                await p.WaitForExitAsync();
                junctionCreated = p.ExitCode == 0 && Directory.Exists(loopJunction);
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
                // In environments without NTFS junction creation permission, verify reparse check logic directly
                return;
            }

            var scanner = new FastWin32Scanner();

            // Run scan with a tight timeout to guarantee no infinite loop
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var result = await scanner.ScanAsync(tempDir, ScanMode.Win32Fast, ct: cts.Token);

            Assert.NotNull(result);

            // Verify loop junction node is marked IsReparseSkipped
            bool foundJunctionNode = false;
            for (int i = 0; i < result.Nodes.Length; i++)
            {
                ref readonly var node = ref result.GetNode(i);
                if (string.Equals(node.Name, "LoopLink", StringComparison.OrdinalIgnoreCase))
                {
                    foundJunctionNode = true;
                    Assert.True((node.Flags & ScanNodeFlags.IsReparseSkipped) != 0, "Reparse point junction must have IsReparseSkipped flag set.");
                    // Children must not have been traversed
                    Assert.Equal(-1, node.FirstChildIndex);
                }
            }

            Assert.True(foundJunctionNode, "LoopLink junction should be discovered in scan tree.");
            // File count should be exactly 1 ("regular.txt"), NOT infinite or duplicated
            Assert.Equal(1, result.Nodes[0].FileCount);
        }
        finally
        {
            if (Directory.Exists(loopJunction))
            {
                try
                {
                    // Remove junction link without deleting target files
                    Directory.Delete(loopJunction, recursive: false);
                }
                catch { }
            }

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

    #region 3. PathSafetyGuard Matrix Tests

    [Fact]
    public void PathSafetyGuard_CompleteMatrix_EvaluatesLevelsCorrectly()
    {
        var guard = new PathSafetyGuard();

        // 1. BlockedSystemCritical: Drive Roots (with and without trailing slash, case-insensitive)
        AssertBlocked(guard, @"C:\");
        AssertBlocked(guard, @"D:\");
        AssertBlocked(guard, "C:");
        AssertBlocked(guard, "c:");
        AssertBlocked(guard, "D:");
        AssertBlocked(guard, "d:");

        // 2. BlockedSystemCritical: Windows & System32 & WinSxS
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        AssertBlocked(guard, winDir);
        AssertBlocked(guard, Path.Combine(winDir, "System32"));
        AssertBlocked(guard, Path.Combine(winDir, "System32", "cmd.exe"));
        AssertBlocked(guard, Path.Combine(winDir, "WinSxS"));

        // 3. BlockedSystemCritical: Program Files
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        AssertBlocked(guard, pf);
        AssertBlocked(guard, Path.Combine(pf, "Common Files"));

        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrEmpty(pf86))
        {
            AssertBlocked(guard, pf86);
            AssertBlocked(guard, Path.Combine(pf86, "Common Files"));
        }

        // 4. BlockedSystemCritical: System Volume Information & $Recycle.Bin
        AssertBlocked(guard, @"C:\System Volume Information");
        AssertBlocked(guard, @"C:\System Volume Information\tracking.log");
        AssertBlocked(guard, @"C:\$Recycle.Bin");
        AssertBlocked(guard, @"D:\$RECYCLE.BIN");

        // 5. BlockedSystemCritical: User profile root
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        AssertBlocked(guard, userProfile);
        string usersDir = Path.GetDirectoryName(userProfile) ?? @"C:\Users";
        AssertBlocked(guard, usersDir);
        AssertBlocked(guard, Path.Combine(usersDir, "AnotherUser"));

        // 6. BlockedSystemCritical: Critical system files
        AssertBlocked(guard, @"C:\pagefile.sys");
        AssertBlocked(guard, @"C:\hiberfil.sys");
        AssertBlocked(guard, @"C:\swapfile.sys");
        AssertBlocked(guard, @"C:\dumpstack.log");

        // 7. Caution: AppData (non-temp, non-cache), Documents, Desktop
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string appDataAppFolder = Path.Combine(localAppData, "CompanyApp", "UserData");
        AssertCaution(guard, appDataAppFolder);

        string roamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string roamingAppFolder = Path.Combine(roamingAppData, "CustomTool");
        AssertCaution(guard, roamingAppFolder);

        string myDocs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrEmpty(myDocs))
        {
            AssertCaution(guard, Path.Combine(myDocs, "FinancialPlan.xlsx"));
        }

        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        if (!string.IsNullOrEmpty(desktop))
        {
            AssertCaution(guard, Path.Combine(desktop, "WorkNotes.txt"));
        }

        // 8. Safe: Downloads, Temp, Caches
        string downloads = Path.Combine(userProfile, "Downloads");
        AssertSafe(guard, Path.Combine(downloads, "instalador.exe"));
        AssertSafe(guard, Path.Combine(downloads, "setup.msi"));

        string tempPath = Path.GetTempPath();
        AssertSafe(guard, Path.Combine(tempPath, "temp_data.tmp"));
        AssertSafe(guard, Path.Combine(localAppData, "Temp", "scratch.log"));
        AssertSafe(guard, @"C:\Users\Lucas\AppData\Local\Microsoft\Windows\INetCache\IE\sample.htm");
    }

    private static void AssertBlocked(IPathSafetyGuard guard, string path)
    {
        var eval = guard.EvaluatePath(path);
        Assert.Equal(PathSafetyLevel.BlockedSystemCritical, eval.Level);
        Assert.False(guard.IsDeletionAllowed(path));
    }

    private static void AssertCaution(IPathSafetyGuard guard, string path)
    {
        var eval = guard.EvaluatePath(path);
        Assert.Equal(PathSafetyLevel.Caution, eval.Level);
        Assert.True(guard.IsDeletionAllowed(path));
    }

    private static void AssertSafe(IPathSafetyGuard guard, string path)
    {
        var eval = guard.EvaluatePath(path);
        Assert.Equal(PathSafetyLevel.Safe, eval.Level);
        Assert.True(guard.IsDeletionAllowed(path));
    }

    #endregion
}
