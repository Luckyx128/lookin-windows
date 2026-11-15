using Lookin.Core.Interfaces;
using Lookin.Core.Models;

namespace Lookin.Core.Safety;

public sealed class PathSafetyGuard : IPathSafetyGuard
{
    private static readonly HashSet<string> CriticalSystemFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "pagefile.sys",
        "hiberfil.sys",
        "swapfile.sys",
        "dumpstack.log",
        "bootmgr",
        "bootnxt",
        "ntldr",
        "bootsect.bak"
    };

    public PathSafetyGuard()
    {
    }

    public PathSafetyResult EvaluatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new PathSafetyResult(PathSafetyLevel.BlockedSystemCritical, "Caminho inválido ou vazio.");

        string fullPath;
        try
        {
            string expanded = Environment.ExpandEnvironmentVariables(path.Trim());
            if (expanded.Length == 2 && char.IsLetter(expanded[0]) && expanded[1] == ':')
            {
                expanded += "\\";
            }
            fullPath = Path.GetFullPath(expanded);
        }
        catch (Exception ex)
        {
            return new PathSafetyResult(PathSafetyLevel.BlockedSystemCritical, $"Caminho malformado: {ex.Message}");
        }

        string normalized = fullPath.TrimEnd('\\', '/');
        string? root = Path.GetPathRoot(fullPath);
        string normalizedRoot = (root ?? string.Empty).TrimEnd('\\', '/');

        // 1. Bloqueia raiz da unidade de disco (ex: C:\, D:\)
        if (string.IsNullOrEmpty(normalized) || string.Equals(normalized, normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return new PathSafetyResult(PathSafetyLevel.BlockedSystemCritical, "A raiz da unidade de disco é protegida contra exclusão.");
        }

        // 2. Arquivos críticos do sistema na raiz ou em qualquer local
        string fileName = Path.GetFileName(fullPath);
        if (!string.IsNullOrEmpty(fileName) && CriticalSystemFiles.Contains(fileName))
        {
            return new PathSafetyResult(PathSafetyLevel.BlockedSystemCritical, $"Arquivo crítico do sistema Windows ({fileName}) não pode ser excluído.");
        }

        // 3. System Volume Information
        if (normalized.Contains("System Volume Information", StringComparison.OrdinalIgnoreCase))
        {
            return new PathSafetyResult(PathSafetyLevel.BlockedSystemCritical, "System Volume Information contém metadados de VSS e integridade de partição.");
        }

        // 4. Lixeira ($Recycle.Bin)
        if (normalized.Contains("$Recycle.Bin", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase))
        {
            return new PathSafetyResult(PathSafetyLevel.BlockedSystemCritical, "Gerenciador interno da Lixeira do Windows ($Recycle.Bin).");
        }

        // 5. Partição / Pasta Recovery (WinRE)
        if (normalized.EndsWith(":\\Recovery", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains(":\\Recovery\\", StringComparison.OrdinalIgnoreCase))
        {
            return new PathSafetyResult(PathSafetyLevel.BlockedSystemCritical, "Ambiente de Recuperação do Windows (WinRE) é protegido.");
        }

        // 6. Diretório do Windows e todas as suas subpastas (ex: C:\Windows, System32, WinSxS)
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
        if (!string.IsNullOrEmpty(winDir) && IsSameOrSubPath(normalized, winDir))
        {
            return new PathSafetyResult(PathSafetyLevel.BlockedSystemCritical, "Pastas e arquivos do Windows são protegidos contra exclusão.");
        }

        // 7. Program Files e Program Files (x86)
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\');
        if (!string.IsNullOrEmpty(pf) && IsSameOrSubPath(normalized, pf))
        {
            return new PathSafetyResult(PathSafetyLevel.BlockedSystemCritical, "Program Files contém softwares instalados e deve ser removido via Configurações do Windows.");
        }

        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).TrimEnd('\\');
        if (!string.IsNullOrEmpty(pf86) && IsSameOrSubPath(normalized, pf86))
        {
            return new PathSafetyResult(PathSafetyLevel.BlockedSystemCritical, "Program Files (x86) contém softwares instalados e deve ser removido via Configurações do Windows.");
        }

        // 8. ProgramData\Microsoft
        string progData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData).TrimEnd('\\');
        if (!string.IsNullOrEmpty(progData))
        {
            string progDataMs = Path.Combine(progData, "Microsoft");
            if (IsSameOrSubPath(normalized, progDataMs))
            {
                return new PathSafetyResult(PathSafetyLevel.BlockedSystemCritical, "Dados de sistema e serviços em ProgramData\\Microsoft são protegidos.");
            }
        }

        // 9. Raiz do perfil de usuário (ex: C:\Users\Lucas em si) ou C:\Users
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
        string usersDir = Path.GetDirectoryName(userProfile) ?? @"C:\Users";
        usersDir = usersDir.TrimEnd('\\');

        if (string.Equals(normalized, usersDir, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, userProfile, StringComparison.OrdinalIgnoreCase))
        {
            return new PathSafetyResult(PathSafetyLevel.BlockedSystemCritical, "A raiz do perfil de usuário não pode ser excluída.");
        }

        // Se for qualquer outra pasta de usuário direta em C:\Users\<outro_usuario>
        string? parentDir = Path.GetDirectoryName(normalized);
        if (parentDir is not null && string.Equals(parentDir.TrimEnd('\\'), usersDir, StringComparison.OrdinalIgnoreCase))
        {
            return new PathSafetyResult(PathSafetyLevel.BlockedSystemCritical, "A raiz do perfil de usuário não pode ser excluída.");
        }

        // 10. Caches e temporários seguros para limpeza (Safe)
        if (IsSafeCacheOrTempPath(normalized, userProfile))
        {
            return new PathSafetyResult(PathSafetyLevel.Safe, "Pasta de cache, temporários ou downloads seguro para limpeza.");
        }

        // 11. Caution: AppData, Documents, Desktop, Pictures, Videos, Music
        string appDataRoaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData).TrimEnd('\\');
        string appDataLocal = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData).TrimEnd('\\');
        string appDataLocalLow = Path.Combine(userProfile, "AppData", "LocalLow");

        if (IsSameOrSubPath(normalized, appDataRoaming) ||
            IsSameOrSubPath(normalized, appDataLocal) ||
            IsSameOrSubPath(normalized, appDataLocalLow))
        {
            return new PathSafetyResult(PathSafetyLevel.Caution, "Pasta AppData pode conter configurações e bancos de dados de aplicativos.");
        }

        string myDocs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments).TrimEnd('\\');
        if (!string.IsNullOrEmpty(myDocs) && IsSameOrSubPath(normalized, myDocs))
        {
            return new PathSafetyResult(PathSafetyLevel.Caution, "Documentos pessoais do usuário requerem confirmação antes da exclusão.");
        }

        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop).TrimEnd('\\');
        if (!string.IsNullOrEmpty(desktop) && IsSameOrSubPath(normalized, desktop))
        {
            return new PathSafetyResult(PathSafetyLevel.Caution, "Área de Trabalho contém atalhos e arquivos visíveis do usuário.");
        }

        string myPictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures).TrimEnd('\\');
        if (!string.IsNullOrEmpty(myPictures) && IsSameOrSubPath(normalized, myPictures))
        {
            return new PathSafetyResult(PathSafetyLevel.Caution, "Imagens e fotos pessoais do usuário.");
        }

        string myVideos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos).TrimEnd('\\');
        if (!string.IsNullOrEmpty(myVideos) && IsSameOrSubPath(normalized, myVideos))
        {
            return new PathSafetyResult(PathSafetyLevel.Caution, "Vídeos e mídias do usuário.");
        }

        string myMusic = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic).TrimEnd('\\');
        if (!string.IsNullOrEmpty(myMusic) && IsSameOrSubPath(normalized, myMusic))
        {
            return new PathSafetyResult(PathSafetyLevel.Caution, "Biblioteca de músicas do usuário.");
        }

        // 12. Safe: Arquivos e pastas normais de usuário
        return new PathSafetyResult(PathSafetyLevel.Safe, "Arquivo ou pasta de usuário seguro para exclusão.");
    }

    public bool IsDeletionAllowed(string path)
    {
        var evaluation = EvaluatePath(path);
        return evaluation.Level != PathSafetyLevel.BlockedSystemCritical;
    }

    private static bool IsSameOrSubPath(string path, string basePath)
    {
        if (string.Equals(path, basePath, StringComparison.OrdinalIgnoreCase))
            return true;

        if (path.StartsWith(basePath, StringComparison.OrdinalIgnoreCase))
        {
            if (path.Length > basePath.Length && (path[basePath.Length] == '\\' || path[basePath.Length] == '/'))
                return true;
        }

        return false;
    }

    private static bool IsSafeCacheOrTempPath(string normalized, string userProfile)
    {
        // Downloads
        string downloads = Path.Combine(userProfile, "Downloads");
        if (IsSameOrSubPath(normalized, downloads))
            return true;

        // Temp folders
        if (normalized.Contains("\\Temp\\", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith("\\Temp", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("\\INetCache\\", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("\\CrashDumps\\", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Package and Dev caches
        if (normalized.Contains("\\node_modules\\", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith("\\node_modules", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("\\.nuget\\packages", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("\\.gradle\\caches", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("\\__pycache__\\", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith("\\__pycache__", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("\\Caches\\", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith("\\Caches", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }
}
