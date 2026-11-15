using CommunityToolkit.Mvvm.ComponentModel;
using Lookin.Core.Models;

namespace Lookin.App.ViewModels;

public sealed class BreadcrumbItem
{
    public required string Name { get; init; }
    public required int NodeIndex { get; init; }
    public required string FullPath { get; init; }
}

public sealed partial class ScanNodeDisplayItem : ObservableObject
{
    public required int NodeIndex { get; init; }
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public required bool IsDirectory { get; init; }
    public required FileCategory Category { get; init; }
    public required string CategoryName { get; init; }
    public required string CategoryColorHex { get; init; }
    public required long SizeOnDisk { get; init; }
    public required long LogicalSize { get; init; }
    public required string FormattedSizeOnDisk { get; init; }
    public required string FormattedLogicalSize { get; init; }
    public required double Percentage { get; init; }
    public required DateTimeOffset ModifiedDate { get; init; }
    public required bool IsCloud { get; init; }
    public required bool IsCompressed { get; init; }
    public required bool IsSparse { get; init; }
    public required bool IsProtected { get; init; }

    [ObservableProperty]
    private bool _isSelected;

    public string StatusBadges
    {
        get
        {
            var list = new List<string>();
            if (IsCloud) list.Add("☁ Nuvem");
            if (IsCompressed) list.Add("🗜 Comprimido");
            if (IsSparse) list.Add("⚡ Esparso");
            if (IsProtected) list.Add("🔒 Protegido");
            return string.Join(" ", list);
        }
    }
}

public sealed partial class DuplicateGroupDisplayItem : ObservableObject
{
    public required string Hash { get; init; }
    public required long FileSize { get; init; }
    public required string FormattedSize { get; init; }
    public required long WastedBytes { get; init; }
    public required string FormattedWasted { get; init; }
    public required IReadOnlyList<string> FilePaths { get; init; }

    [ObservableProperty]
    private bool _isSelected;
}
