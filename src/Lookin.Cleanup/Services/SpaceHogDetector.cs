using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Lookin.Cleanup.Contracts;
using Lookin.Core.Models;

namespace Lookin.Cleanup.Services;

public sealed class SpaceHogDetector : ISpaceHogDetector
{
    public SpaceHogDetector()
    {
    }

    public async Task<IReadOnlyList<SpaceHogCandidate>> DetectAsync(
        IEnumerable<ScanResult>? availableScans = null,
        CancellationToken ct = default)
    {
        return await Task.Run<IReadOnlyList<SpaceHogCandidate>>(() =>
        {
            var candidates = new List<SpaceHogCandidate>();

            // 1. Recycle Bin
            ct.ThrowIfCancellationRequested();
            var recycleCandidate = GetRecycleBinCandidate();
            if (recycleCandidate != null)
                candidates.Add(recycleCandidate);

            // 2. User Temp (%TEMP%)
            ct.ThrowIfCancellationRequested();
            var userTempCandidate = GetUserTempCandidate();
            if (userTempCandidate != null)
                candidates.Add(userTempCandidate);

            // 3. Windows Temp (C:\Windows\Temp)
            ct.ThrowIfCancellationRequested();
            var winTempCandidate = GetWindowsTempCandidate();
            if (winTempCandidate != null)
                candidates.Add(winTempCandidate);

            // 4. Windows Update Download Cache (SoftwareDistribution\Download)
            ct.ThrowIfCancellationRequested();
            var softDistCandidate = GetSoftwareDistributionCandidate();
            if (softDistCandidate != null)
                candidates.Add(softDistCandidate);

            // 5. Delivery Optimization Cache
            ct.ThrowIfCancellationRequested();
            var deliveryOptCandidate = GetDeliveryOptimizationCandidate();
            if (deliveryOptCandidate != null)
                candidates.Add(deliveryOptCandidate);

            // 6. Browser Caches (Edge, Chrome, Brave)
            ct.ThrowIfCancellationRequested();
            candidates.AddRange(GetBrowserCacheCandidates());

            // 7. Developer Caches (.nuget, .gradle, pip/uv, npm/pnpm)
            ct.ThrowIfCancellationRequested();
            candidates.AddRange(GetDeveloperCacheCandidates());

            // 8. System Diagnostics (hiberfil.sys, pagefile.sys, WSL/Docker ext4.vhdx)
            ct.ThrowIfCancellationRequested();
            candidates.AddRange(GetSystemDiagnosticCandidates());

            // 9. Scan-based detections (old node_modules, .dart_tool, large old files)
            if (availableScans != null)
            {
                ct.ThrowIfCancellationRequested();
                candidates.AddRange(GetScanBasedCandidates(availableScans));
            }

            return candidates;
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DuplicateGroup>> FindLargeDuplicatesAsync(
        IEnumerable<ScanResult> scans,
        long minFileSizeBytes = 10L * 1024 * 1024,
        int maxGroups = 100,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        return await Task.Run(async () =>
        {
            var scanList = scans.ToList();
            if (scanList.Count == 0)
                return (IReadOnlyList<DuplicateGroup>)Array.Empty<DuplicateGroup>();

            progress?.Report("Coletando arquivos candidatos a duplicatas...");

            // Extract all candidate files >= minFileSizeBytes
            var candidateFiles = new List<(string FullPath, long Size)>();

            foreach (var scan in scanList)
            {
                ct.ThrowIfCancellationRequested();
                for (int i = 1; i < scan.Nodes.Length; i++)
                {
                    ref readonly var node = ref scan.Nodes[i];
                    if (node.IsDirectory || node.IsCloudPlaceholder || (node.Flags & ScanNodeFlags.IsReparseSkipped) != 0)
                        continue;

                    if (node.SizeOnDisk >= minFileSizeBytes)
                    {
                        string path = scan.GetFullPath(i);
                        candidateFiles.Add((path, node.SizeOnDisk));
                    }
                }
            }

            if (candidateFiles.Count < 2)
                return (IReadOnlyList<DuplicateGroup>)Array.Empty<DuplicateGroup>();

            progress?.Report($"Estágio 1: Agrupando {candidateFiles.Count} arquivos por tamanho idêntico...");

            // Stage 1: Group by identical file size
            var sizeGroups = candidateFiles
                .GroupBy(f => f.Size)
                .Where(g => g.Count() > 1)
                .ToList();

            if (sizeGroups.Count == 0)
                return (IReadOnlyList<DuplicateGroup>)Array.Empty<DuplicateGroup>();

            int candidateCount = sizeGroups.Sum(g => g.Count());
            progress?.Report($"Estágio 2: Calculando hash parcial (64 KB início + fim) em {candidateCount} arquivos...");

            // Stage 2: Partial hash 64KB (start + end)
            var partialHashGroups = new Dictionary<string, List<(string Path, long Size)>>();
            const int partialChunkSize = 64 * 1024; // 64 KB

            foreach (var group in sizeGroups)
            {
                ct.ThrowIfCancellationRequested();
                long size = group.Key;

                foreach (var item in group)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!File.Exists(item.FullPath))
                        continue;

                    string? partialHash = await ComputePartialHashAsync(item.FullPath, size, partialChunkSize, ct).ConfigureAwait(false);
                    if (partialHash == null)
                        continue;

                    string key = $"{size}_{partialHash}";
                    if (!partialHashGroups.TryGetValue(key, out var list))
                    {
                        list = new List<(string Path, long Size)>();
                        partialHashGroups[key] = list;
                    }
                    list.Add(item);
                }
            }

            var partialCandidates = partialHashGroups.Values.Where(g => g.Count > 1).ToList();
            if (partialCandidates.Count == 0)
                return (IReadOnlyList<DuplicateGroup>)Array.Empty<DuplicateGroup>();

            int fullHashCandidateCount = partialCandidates.Sum(g => g.Count);
            progress?.Report($"Estágio 3: Calculando SHA-256 completo em {fullHashCandidateCount} candidatos pré-filtrados...");

            // Stage 3: Full SHA-256 only on files that matched partial hash
            var fullHashGroups = new Dictionary<string, (long Size, List<string> Paths)>();

            foreach (var group in partialCandidates)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var item in group)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!File.Exists(item.Path))
                        continue;

                    string? fullHashHex = await ComputeFullSha256HexAsync(item.Path, ct).ConfigureAwait(false);
                    if (fullHashHex == null)
                        continue;

                    string key = $"{item.Size}_{fullHashHex}";
                    if (!fullHashGroups.TryGetValue(key, out var entry))
                    {
                        entry = (item.Size, new List<string>());
                        fullHashGroups[key] = entry;
                    }
                    entry.Paths.Add(item.Path);
                }
            }

            var results = new List<DuplicateGroup>();
            foreach (var (key, (size, paths)) in fullHashGroups)
            {
                if (paths.Count > 1)
                {
                    string hashHex = key.Substring(key.IndexOf('_') + 1);
                    long wastedBytes = size * (paths.Count - 1);
                    results.Add(new DuplicateGroup(hashHex, size, wastedBytes, paths));
                }
            }

            results.Sort((a, b) => b.WastedBytes.CompareTo(a.WastedBytes));
            if (results.Count > maxGroups)
                results.RemoveRange(maxGroups, results.Count - maxGroups);

            progress?.Report($"Concluído: {results.Count} grupos de duplicatas identificados.");
            return (IReadOnlyList<DuplicateGroup>)results;
        }, ct).ConfigureAwait(false);
    }

    private static async Task<string?> ComputePartialHashAsync(string filePath, long fileSize, int chunkSize, CancellationToken ct)
    {
        try
        {
            await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var sha = SHA256.Create();

            if (fileSize <= chunkSize * 2)
            {
                byte[] allBytes = new byte[fileSize];
                int read = await fs.ReadAsync(allBytes.AsMemory(0, (int)fileSize), ct).ConfigureAwait(false);
                byte[] hash = sha.ComputeHash(allBytes, 0, read);
                return Convert.ToHexString(hash);
            }

            byte[] buffer = new byte[chunkSize * 2];
            int readStart = await fs.ReadAsync(buffer.AsMemory(0, chunkSize), ct).ConfigureAwait(false);

            fs.Seek(fileSize - chunkSize, SeekOrigin.Begin);
            int readEnd = await fs.ReadAsync(buffer.AsMemory(chunkSize, chunkSize), ct).ConfigureAwait(false);

            byte[] combinedHash = sha.ComputeHash(buffer, 0, readStart + readEnd);
            return Convert.ToHexString(combinedHash);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string?> ComputeFullSha256HexAsync(string filePath, CancellationToken ct)
    {
        try
        {
            await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            byte[] hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
            return Convert.ToHexString(hash);
        }
        catch
        {
            return null;
        }
    }

    private static SpaceHogCandidate? GetRecycleBinCandidate()
    {
        try
        {
            var rbInfo = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
            int hr = SHQueryRecycleBinW(null, ref rbInfo);
            if (hr == 0 && rbInfo.i64Size > 0)
            {
                return new SpaceHogCandidate(
                    Id: "recycle_bin",
                    Title: "Lixeira do Windows",
                    Description: "Arquivos excluídos pelo usuário que ainda ocupam espaço nos discos.",
                    CategoryName: "Lixeira",
                    Safety: SpaceHogSafety.SafeToClean,
                    ReclaimableBytes: rbInfo.i64Size,
                    ItemCount: (int)Math.Min(int.MaxValue, rbInfo.i64NumItems),
                    TargetPaths: new[] { "$Recycle.Bin" });
            }
        }
        catch
        {
            // Ignore
        }
        return null;
    }

    private static SpaceHogCandidate? GetUserTempCandidate()
    {
        string tempPath = Path.GetTempPath();
        if (!Directory.Exists(tempPath))
            return null;

        var (size, count) = MeasureDirectorySafely(tempPath);
        if (size <= 0)
            return null;

        return new SpaceHogCandidate(
            Id: "user_temp",
            Title: "Arquivos Temporários do Usuário (%TEMP%)",
            Description: "Caches temporários, logs de instalação e arquivos de sessão descartáveis.",
            CategoryName: "Temporários",
            Safety: SpaceHogSafety.SafeToClean,
            ReclaimableBytes: size,
            ItemCount: count,
            TargetPaths: new[] { tempPath });
    }

    private static SpaceHogCandidate? GetWindowsTempCandidate()
    {
        string winTemp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
        if (!Directory.Exists(winTemp))
            return null;

        var (size, count) = MeasureDirectorySafely(winTemp);
        if (size <= 0)
            return null;

        return new SpaceHogCandidate(
            Id: "windows_temp",
            Title: "Arquivos Temporários do Sistema (Windows\\Temp)",
            Description: "Arquivos de log e temporários de instaladores e serviços do sistema.",
            CategoryName: "Temporários",
            Safety: SpaceHogSafety.SafeToClean,
            ReclaimableBytes: size,
            ItemCount: count,
            TargetPaths: new[] { winTemp });
    }

    private static SpaceHogCandidate? GetSoftwareDistributionCandidate()
    {
        string softDist = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SoftwareDistribution", "Download");
        if (!Directory.Exists(softDist))
            return null;

        var (size, count) = MeasureDirectorySafely(softDist);
        if (size <= 0)
            return null;

        return new SpaceHogCandidate(
            Id: "windows_update_download",
            Title: "Downloads do Windows Update",
            Description: "Pacotes de atualização já descompactados ou aplicados pelo Windows Update.",
            CategoryName: "Windows Update",
            Safety: SpaceHogSafety.SafeToClean,
            ReclaimableBytes: size,
            ItemCount: count,
            TargetPaths: new[] { softDist });
    }

    private static SpaceHogCandidate? GetDeliveryOptimizationCandidate()
    {
        var paths = new List<string>();
        string doPath1 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SoftwareDistribution", "DeliveryOptimization");
        if (Directory.Exists(doPath1)) paths.Add(doPath1);

        string doPath2 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Microsoft", "Network", "Downloader");
        if (Directory.Exists(doPath2)) paths.Add(doPath2);

        if (paths.Count == 0)
            return null;

        long totalSize = 0;
        int totalCount = 0;
        foreach (var p in paths)
        {
            var (sz, cnt) = MeasureDirectorySafely(p);
            totalSize += sz;
            totalCount += cnt;
        }

        if (totalSize <= 0)
            return null;

        return new SpaceHogCandidate(
            Id: "delivery_optimization",
            Title: "Cache de Otimização de Entrega",
            Description: "Caches compartilhados pela rede para downloads de aplicativos e atualizações da Microsoft Store.",
            CategoryName: "Windows Update",
            Safety: SpaceHogSafety.SafeToClean,
            ReclaimableBytes: totalSize,
            ItemCount: totalCount,
            TargetPaths: paths);
    }

    private static IEnumerable<SpaceHogCandidate> GetBrowserCacheCandidates()
    {
        string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        // Microsoft Edge
        var edgePaths = new[]
        {
            Path.Combine(localApp, "Microsoft", "Edge", "User Data", "Default", "Cache"),
            Path.Combine(localApp, "Microsoft", "Edge", "User Data", "Default", "Code Cache")
        }.Where(Directory.Exists).ToList();

        if (edgePaths.Count > 0)
        {
            var (size, count) = MeasurePaths(edgePaths);
            if (size > 0)
            {
                yield return new SpaceHogCandidate(
                    Id: "browser_cache_edge",
                    Title: "Cache do Microsoft Edge",
                    Description: "Imagens, scripts e páginas em cache do navegador Edge.",
                    CategoryName: "Navegadores",
                    Safety: SpaceHogSafety.SafeToClean,
                    ReclaimableBytes: size,
                    ItemCount: count,
                    TargetPaths: edgePaths);
            }
        }

        // Google Chrome
        var chromePaths = new[]
        {
            Path.Combine(localApp, "Google", "Chrome", "User Data", "Default", "Cache"),
            Path.Combine(localApp, "Google", "Chrome", "User Data", "Default", "Code Cache")
        }.Where(Directory.Exists).ToList();

        if (chromePaths.Count > 0)
        {
            var (size, count) = MeasurePaths(chromePaths);
            if (size > 0)
            {
                yield return new SpaceHogCandidate(
                    Id: "browser_cache_chrome",
                    Title: "Cache do Google Chrome",
                    Description: "Caches de navegação, arquivos temporários da web e shaders do Chrome.",
                    CategoryName: "Navegadores",
                    Safety: SpaceHogSafety.SafeToClean,
                    ReclaimableBytes: size,
                    ItemCount: count,
                    TargetPaths: chromePaths);
            }
        }

        // Brave Browser
        var bravePaths = new[]
        {
            Path.Combine(localApp, "BraveSoftware", "Brave-Browser", "User Data", "Default", "Cache"),
            Path.Combine(localApp, "BraveSoftware", "Brave-Browser", "User Data", "Default", "Code Cache")
        }.Where(Directory.Exists).ToList();

        if (bravePaths.Count > 0)
        {
            var (size, count) = MeasurePaths(bravePaths);
            if (size > 0)
            {
                yield return new SpaceHogCandidate(
                    Id: "browser_cache_brave",
                    Title: "Cache do Brave Browser",
                    Description: "Caches de navegação e arquivos de cache de código do Brave.",
                    CategoryName: "Navegadores",
                    Safety: SpaceHogSafety.SafeToClean,
                    ReclaimableBytes: size,
                    ItemCount: count,
                    TargetPaths: bravePaths);
            }
        }
    }

    private static IEnumerable<SpaceHogCandidate> GetDeveloperCacheCandidates()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        // .nuget
        string nugetPath = Path.Combine(userProfile, ".nuget", "packages");
        if (Directory.Exists(nugetPath))
        {
            var (sz, cnt) = MeasureDirectorySafely(nugetPath);
            if (sz > 0)
            {
                yield return new SpaceHogCandidate(
                    Id: "dev_cache_nuget",
                    Title: "Cache Global de Pacotes NuGet",
                    Description: "Pacotes .NET e dependências baixadas em ~/.nuget/packages. Podem ser restaurados com 'dotnet restore'.",
                    CategoryName: "Desenvolvimento",
                    Safety: SpaceHogSafety.SafeToClean,
                    ReclaimableBytes: sz,
                    ItemCount: cnt,
                    TargetPaths: new[] { nugetPath },
                    GuidanceCommand: "dotnet nuget locals all --clear");
            }
        }

        // .gradle
        string gradlePath = Path.Combine(userProfile, ".gradle", "caches");
        if (Directory.Exists(gradlePath))
        {
            var (sz, cnt) = MeasureDirectorySafely(gradlePath);
            if (sz > 0)
            {
                yield return new SpaceHogCandidate(
                    Id: "dev_cache_gradle",
                    Title: "Cache de Builds do Gradle",
                    Description: "Caches de dependências Java, Kotlin e Android baixadas pelo Gradle.",
                    CategoryName: "Desenvolvimento",
                    Safety: SpaceHogSafety.SafeToClean,
                    ReclaimableBytes: sz,
                    ItemCount: cnt,
                    TargetPaths: new[] { gradlePath });
            }
        }

        // pip / uv
        var pipUvPaths = new[]
        {
            Path.Combine(localApp, "pip", "cache"),
            Path.Combine(localApp, "uv", "cache")
        }.Where(Directory.Exists).ToList();

        if (pipUvPaths.Count > 0)
        {
            var (sz, cnt) = MeasurePaths(pipUvPaths);
            if (sz > 0)
            {
                yield return new SpaceHogCandidate(
                    Id: "dev_cache_pip_uv",
                    Title: "Cache de Pacotes Python (pip/uv)",
                    Description: "Wheels e tarballs de pacotes Python em cache.",
                    CategoryName: "Desenvolvimento",
                    Safety: SpaceHogSafety.SafeToClean,
                    ReclaimableBytes: sz,
                    ItemCount: cnt,
                    TargetPaths: pipUvPaths,
                    GuidanceCommand: "pip cache purge");
            }
        }

        // npm / pnpm
        var npmPaths = new[]
        {
            Path.Combine(localApp, "npm-cache"),
            Path.Combine(localApp, "pnpm", "store"),
            Path.Combine(userProfile, ".pnpm-store")
        }.Where(Directory.Exists).ToList();

        if (npmPaths.Count > 0)
        {
            var (sz, cnt) = MeasurePaths(npmPaths);
            if (sz > 0)
            {
                yield return new SpaceHogCandidate(
                    Id: "dev_cache_npm_pnpm",
                    Title: "Cache Global de Módulos (npm/pnpm)",
                    Description: "Módulos JavaScript baixados pelo npm e pnpm no repositório global da máquina.",
                    CategoryName: "Desenvolvimento",
                    Safety: SpaceHogSafety.SafeToClean,
                    ReclaimableBytes: sz,
                    ItemCount: cnt,
                    TargetPaths: npmPaths,
                    GuidanceCommand: "npm cache clean --force");
            }
        }
    }

    private static IEnumerable<SpaceHogCandidate> GetSystemDiagnosticCandidates()
    {
        // hiberfil.sys
        const string hiberfil = @"C:\hiberfil.sys";
        if (File.Exists(hiberfil))
        {
            long size = 0;
            try { size = new FileInfo(hiberfil).Length; } catch { }
            if (size > 0)
            {
                yield return new SpaceHogCandidate(
                    Id: "system_hiberfil",
                    Title: "Arquivo de Hibernação do Sistema (hiberfil.sys)",
                    Description: "Espaço reservado pelo Windows para salvar o estado da memória RAM na hibernação. Se não utiliza hibernação, desative no Prompt de Comando.",
                    CategoryName: "Sistema",
                    Safety: SpaceHogSafety.SystemManagedInfoOnly,
                    ReclaimableBytes: size,
                    ItemCount: 1,
                    TargetPaths: new[] { hiberfil },
                    GuidanceCommand: "powercfg /hibernate off");
            }
        }

        // pagefile.sys / swapfile.sys
        const string pagefile = @"C:\pagefile.sys";
        const string swapfile = @"C:\swapfile.sys";
        var pagePaths = new List<string>();
        long pageTotal = 0;

        if (File.Exists(pagefile))
        {
            try
            {
                pageTotal += new FileInfo(pagefile).Length;
                pagePaths.Add(pagefile);
            }
            catch { }
        }
        if (File.Exists(swapfile))
        {
            try
            {
                pageTotal += new FileInfo(swapfile).Length;
                pagePaths.Add(swapfile);
            }
            catch { }
        }

        if (pagePaths.Count > 0 && pageTotal > 0)
        {
            yield return new SpaceHogCandidate(
                Id: "system_pagefile",
                Title: "Memória Virtual do Windows (pagefile.sys)",
                Description: "Arquivos de paginação do sistema gerenciados automaticamente pelo Windows para expansão de RAM.",
                CategoryName: "Sistema",
                Safety: SpaceHogSafety.SystemManagedInfoOnly,
                ReclaimableBytes: pageTotal,
                ItemCount: pagePaths.Count,
                TargetPaths: pagePaths,
                GuidanceCommand: "sysdm.cpl");
        }

        // WSL / Docker ext4.vhdx
        var vhdxCandidates = FindWslDockerVhdxFiles();
        if (vhdxCandidates.Count > 0)
        {
            long totalVhdxSize = vhdxCandidates.Sum(f => f.Size);
            yield return new SpaceHogCandidate(
                Id: "wsl_docker_vhdx",
                Title: "Discos Virtuais WSL / Docker (ext4.vhdx)",
                Description: "Discos virtuais Linux dinâmicos que não diminuem de tamanho após exclusão de arquivos no contêiner ou distro.",
                CategoryName: "Virtualização",
                Safety: SpaceHogSafety.SystemManagedInfoOnly,
                ReclaimableBytes: totalVhdxSize,
                ItemCount: vhdxCandidates.Count,
                TargetPaths: vhdxCandidates.Select(f => f.Path).ToList(),
                GuidanceCommand: "wsl --shutdown && wsl --manage <distro> --compact");
        }
    }

    private static List<(string Path, long Size)> FindWslDockerVhdxFiles()
    {
        var results = new List<(string Path, long Size)>();
        string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        // Docker Desktop WSL disk
        string dockerVhdx = Path.Combine(localApp, "Docker", "wsl", "data", "ext4.vhdx");
        if (File.Exists(dockerVhdx))
        {
            try { results.Add((dockerVhdx, new FileInfo(dockerVhdx).Length)); } catch { }
        }

        // Windows Packages (Canonical, Debian, Ubuntu distros)
        string packagesDir = Path.Combine(localApp, "Packages");
        if (Directory.Exists(packagesDir))
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(packagesDir, "*CanonicalGroupLimited*"))
                {
                    string vhdx = Path.Combine(dir, "LocalState", "ext4.vhdx");
                    if (File.Exists(vhdx))
                    {
                        try { results.Add((vhdx, new FileInfo(vhdx).Length)); } catch { }
                    }
                }

                foreach (var dir in Directory.EnumerateDirectories(packagesDir, "*Ubuntu*"))
                {
                    string vhdx = Path.Combine(dir, "LocalState", "ext4.vhdx");
                    if (File.Exists(vhdx) && !results.Any(r => r.Path.Equals(vhdx, StringComparison.OrdinalIgnoreCase)))
                    {
                        try { results.Add((vhdx, new FileInfo(vhdx).Length)); } catch { }
                    }
                }
            }
            catch
            {
                // Ignore directory enumeration errors
            }
        }

        return results;
    }

    private static IEnumerable<SpaceHogCandidate> GetScanBasedCandidates(IEnumerable<ScanResult> scans)
    {
        var nodeModulesPaths = new List<string>();
        long nodeModulesSize = 0;
        int nodeModulesCount = 0;

        var dartToolPaths = new List<string>();
        long dartToolSize = 0;
        int dartToolCount = 0;

        var largeOldFiles = new List<string>();
        long largeOldSize = 0;
        int largeOldCount = 0;

        long sixtyDaysAgoTicks = DateTimeOffset.UtcNow.AddDays(-60).UtcTicks;
        const long giantFileThreshold = 500L * 1024 * 1024; // 500 MB

        foreach (var scan in scans)
        {
            for (int i = 1; i < scan.Nodes.Length; i++)
            {
                ref readonly var node = ref scan.Nodes[i];

                if (node.IsDirectory)
                {
                    if (string.Equals(node.Name, "node_modules", StringComparison.OrdinalIgnoreCase))
                    {
                        // Check if inactive for > 60 days
                        if (node.ModifiedUtcTicks < sixtyDaysAgoTicks)
                        {
                            string path = scan.GetFullPath(i);
                            nodeModulesPaths.Add(path);
                            nodeModulesSize += node.SizeOnDisk;
                            nodeModulesCount += node.FileCount;
                        }
                    }
                    else if (string.Equals(node.Name, ".dart_tool", StringComparison.OrdinalIgnoreCase))
                    {
                        string path = scan.GetFullPath(i);
                        dartToolPaths.Add(path);
                        dartToolSize += node.SizeOnDisk;
                        dartToolCount += node.FileCount;
                    }
                }
                else
                {
                    // Check for giant old files
                    if (node.SizeOnDisk >= giantFileThreshold && node.ModifiedUtcTicks < sixtyDaysAgoTicks)
                    {
                        string path = scan.GetFullPath(i);
                        largeOldFiles.Add(path);
                        largeOldSize += node.SizeOnDisk;
                        largeOldCount++;
                    }
                }
            }
        }

        if (nodeModulesPaths.Count > 0 && nodeModulesSize > 0)
        {
            yield return new SpaceHogCandidate(
                Id: "dev_old_node_modules",
                Title: "Pastas node_modules Antigas (>60 dias sem alteração)",
                Description: "Pastas de dependências de projetos Node.js inativos. Podem ser restauradas quando necessário via 'npm install' ou 'pnpm install'.",
                CategoryName: "Desenvolvimento",
                Safety: SpaceHogSafety.ReviewRecommended,
                ReclaimableBytes: nodeModulesSize,
                ItemCount: nodeModulesCount,
                TargetPaths: nodeModulesPaths.Take(100).ToList());
        }

        if (dartToolPaths.Count > 0 && dartToolSize > 0)
        {
            yield return new SpaceHogCandidate(
                Id: "dev_dart_tool",
                Title: "Caches de Compilação Dart / Flutter (.dart_tool)",
                Description: "Artefatos de build intermediários de projetos Dart/Flutter. Podem ser recriados com 'flutter pub get'.",
                CategoryName: "Desenvolvimento",
                Safety: SpaceHogSafety.SafeToClean,
                ReclaimableBytes: dartToolSize,
                ItemCount: dartToolCount,
                TargetPaths: dartToolPaths.Take(100).ToList(),
                GuidanceCommand: "flutter clean");
        }

        if (largeOldFiles.Count > 0 && largeOldSize > 0)
        {
            yield return new SpaceHogCandidate(
                Id: "large_old_files",
                Title: "Arquivos Gigantes e Antigos (>500 MB, inativos há >60 dias)",
                Description: "Arquivos de grande volume sem acesso recente. Revise para verificar se ainda são necessários.",
                CategoryName: "Arquivos Grandes",
                Safety: SpaceHogSafety.ReviewRecommended,
                ReclaimableBytes: largeOldSize,
                ItemCount: largeOldCount,
                TargetPaths: largeOldFiles.Take(100).ToList());
        }
    }

    private static (long Size, int Count) MeasurePaths(IEnumerable<string> paths)
    {
        long totalSize = 0;
        int totalCount = 0;
        foreach (var p in paths)
        {
            var (sz, cnt) = MeasureDirectorySafely(p);
            totalSize += sz;
            totalCount += cnt;
        }
        return (totalSize, totalCount);
    }

    private static (long Size, int Count) MeasureDirectorySafely(string dirPath)
    {
        long size = 0;
        int count = 0;

        try
        {
            var dir = new DirectoryInfo(dirPath);
            if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                return (0, 0);

            var queue = new Queue<string>();
            queue.Enqueue(dirPath);

            while (queue.Count > 0)
            {
                string current = queue.Dequeue();
                try
                {
                    var di = new DirectoryInfo(current);
                    if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;

                    foreach (var sub in di.EnumerateDirectories())
                    {
                        if ((sub.Attributes & FileAttributes.ReparsePoint) == 0)
                            queue.Enqueue(sub.FullName);
                    }

                    foreach (var f in di.EnumerateFiles())
                    {
                        if ((f.Attributes & FileAttributes.ReparsePoint) == 0)
                        {
                            size += f.Length;
                            count++;
                        }
                    }
                }
                catch
                {
                    // Skip inaccessible entries
                }
            }
        }
        catch
        {
            // Ignore
        }

        return (size, count);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string? pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);
}
