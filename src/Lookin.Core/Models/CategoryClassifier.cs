using System.Globalization;
using Lookin.Core.Models;

namespace Lookin.Core.Models;

public static class CategoryClassifier
{
    private static readonly Dictionary<string, FileCategory> ExtensionMap = new(StringComparer.OrdinalIgnoreCase)
    {
        // Videos
        [".mp4"] = FileCategory.Videos, [".mkv"] = FileCategory.Videos, [".avi"] = FileCategory.Videos,
        [".mov"] = FileCategory.Videos, [".wmv"] = FileCategory.Videos, [".webm"] = FileCategory.Videos,
        [".flv"] = FileCategory.Videos, [".m4v"] = FileCategory.Videos, [".ts"] = FileCategory.Videos,
        // Photos & Images
        [".jpg"] = FileCategory.PhotosAndImages, [".jpeg"] = FileCategory.PhotosAndImages,
        [".png"] = FileCategory.PhotosAndImages, [".webp"] = FileCategory.PhotosAndImages,
        [".gif"] = FileCategory.PhotosAndImages, [".bmp"] = FileCategory.PhotosAndImages,
        [".heic"] = FileCategory.PhotosAndImages, [".raw"] = FileCategory.PhotosAndImages,
        [".psd"] = FileCategory.PhotosAndImages, [".svg"] = FileCategory.PhotosAndImages,
        [".tiff"] = FileCategory.PhotosAndImages, [".avif"] = FileCategory.PhotosAndImages,
        // Audio
        [".mp3"] = FileCategory.Audio, [".flac"] = FileCategory.Audio, [".wav"] = FileCategory.Audio,
        [".aac"] = FileCategory.Audio, [".ogg"] = FileCategory.Audio, [".m4a"] = FileCategory.Audio,
        [".opus"] = FileCategory.Audio,
        // Documents
        [".pdf"] = FileCategory.Documents, [".doc"] = FileCategory.Documents, [".docx"] = FileCategory.Documents,
        [".xls"] = FileCategory.Documents, [".xlsx"] = FileCategory.Documents, [".ppt"] = FileCategory.Documents,
        [".pptx"] = FileCategory.Documents, [".txt"] = FileCategory.Documents, [".md"] = FileCategory.Documents,
        [".csv"] = FileCategory.Documents, [".epub"] = FileCategory.Documents,
        // Installers & Disk Images
        [".exe"] = FileCategory.InstallersAndImages, [".msi"] = FileCategory.InstallersAndImages,
        [".msix"] = FileCategory.InstallersAndImages, [".iso"] = FileCategory.InstallersAndImages,
        [".img"] = FileCategory.InstallersAndImages, [".zip"] = FileCategory.InstallersAndImages,
        [".rar"] = FileCategory.InstallersAndImages, [".7z"] = FileCategory.InstallersAndImages,
        [".tar"] = FileCategory.InstallersAndImages, [".gz"] = FileCategory.InstallersAndImages,
        [".cab"] = FileCategory.InstallersAndImages,
        // Backups & VMs
        [".vhdx"] = FileCategory.BackupsAndVms, [".vhd"] = FileCategory.BackupsAndVms,
        [".vmdk"] = FileCategory.BackupsAndVms, [".vdi"] = FileCategory.BackupsAndVms,
        [".qcow2"] = FileCategory.BackupsAndVms, [".bak"] = FileCategory.BackupsAndVms,
        [".dmp"] = FileCategory.BackupsAndVms,
        // Dev & Caches
        [".cs"] = FileCategory.DevAndCaches, [".ts"] = FileCategory.DevAndCaches,
        [".tsx"] = FileCategory.DevAndCaches, [".js"] = FileCategory.DevAndCaches,
        [".py"] = FileCategory.DevAndCaches, [".dart"] = FileCategory.DevAndCaches,
        [".cpp"] = FileCategory.DevAndCaches, [".h"] = FileCategory.DevAndCaches,
        [".pdb"] = FileCategory.DevAndCaches, [".nupkg"] = FileCategory.DevAndCaches,
        [".whl"] = FileCategory.DevAndCaches, [".jar"] = FileCategory.DevAndCaches,
        [".o"] = FileCategory.DevAndCaches, [".obj"] = FileCategory.DevAndCaches,
        [".lib"] = FileCategory.DevAndCaches, [".gguf"] = FileCategory.DevAndCaches,
        [".safetensors"] = FileCategory.DevAndCaches, [".onnx"] = FileCategory.DevAndCaches,
        // System
        [".sys"] = FileCategory.System, [".dll"] = FileCategory.System, [".evtx"] = FileCategory.System,
        [".etl"] = FileCategory.System, [".tmp"] = FileCategory.System, [".log"] = FileCategory.System,
        [".dat"] = FileCategory.System, [".wim"] = FileCategory.System, [".esd"] = FileCategory.System,
    };

    private static readonly Dictionary<FileCategory, (string DisplayName, string ColorHex)> MetadataMap = new()
    {
        [FileCategory.System] = ("Sistema Windows", "#64748B"),
        [FileCategory.AppsAndGames] = ("Apps & Jogos", "#6366F1"),
        [FileCategory.Videos] = ("Vídeos & Mídia", "#EC4899"),
        [FileCategory.Documents] = ("Documentos", "#38BDF8"),
        [FileCategory.DevAndCaches] = ("Dev & Caches", "#F59E0B"),
        [FileCategory.InstallersAndImages] = ("Instaladores & Arquivos", "#A855F7"),
        [FileCategory.BackupsAndVms] = ("VMs & Backups", "#EF4444"),
        [FileCategory.PhotosAndImages] = ("Fotos & Imagens", "#10B981"),
        [FileCategory.Audio] = ("Áudio", "#14B8A6"),
        [FileCategory.Other] = ("Outros", "#94A3B8")
    };

    public static FileCategory Classify(ReadOnlySpan<char> fileName, ReadOnlySpan<char> fullDirectoryPath)
    {
        ReadOnlySpan<char> ext = Path.GetExtension(fileName);
        if (!ext.IsEmpty)
        {
            string extStr = ext.ToString();
            if (string.Equals(extStr, ".ts", StringComparison.OrdinalIgnoreCase))
            {
                if (fullDirectoryPath.Contains("src", StringComparison.OrdinalIgnoreCase) ||
                    fullDirectoryPath.Contains("node_modules", StringComparison.OrdinalIgnoreCase))
                    return FileCategory.DevAndCaches;
                return FileCategory.Videos;
            }
            if (ExtensionMap.TryGetValue(extStr, out var cat))
                return cat;
        }

        if (fullDirectoryPath.Contains("node_modules", StringComparison.OrdinalIgnoreCase) ||
            fullDirectoryPath.Contains(".nuget", StringComparison.OrdinalIgnoreCase) ||
            fullDirectoryPath.Contains(".gradle", StringComparison.OrdinalIgnoreCase) ||
            fullDirectoryPath.Contains(".cargo", StringComparison.OrdinalIgnoreCase) ||
            fullDirectoryPath.Contains("__pycache__", StringComparison.OrdinalIgnoreCase))
            return FileCategory.DevAndCaches;

        if (fullDirectoryPath.Contains("\\Windows\\", StringComparison.OrdinalIgnoreCase) ||
            fullDirectoryPath.EndsWith("\\Windows", StringComparison.OrdinalIgnoreCase))
            return FileCategory.System;

        if (fullDirectoryPath.Contains("Program Files", StringComparison.OrdinalIgnoreCase) ||
            fullDirectoryPath.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase) ||
            fullDirectoryPath.Contains("SteamLibrary", StringComparison.OrdinalIgnoreCase) ||
            fullDirectoryPath.Contains("XboxGames", StringComparison.OrdinalIgnoreCase))
            return FileCategory.AppsAndGames;

        return FileCategory.Other;
    }

    public static (string DisplayName, string ColorHex) GetMetadata(FileCategory category)
        => MetadataMap.TryGetValue(category, out var meta) ? meta : ("Outros", "#94A3B8");
}

public static class ByteFormatter
{
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB"];

    public static string Format(long bytes)
    {
        if (bytes < 0) return "-" + Format(-bytes);
        if (bytes < 1024) return $"{bytes} B";

        double value = bytes;
        int unit = 0;
        while (value >= 1024.0 && unit < Units.Length - 1)
        {
            value /= 1024.0;
            unit++;
        }

        string fmt = value >= 100 ? "N0" : value >= 10 ? "N1" : "N2";
        return $"{value.ToString(fmt, PtBr)} {Units[unit]}";
    }
}
