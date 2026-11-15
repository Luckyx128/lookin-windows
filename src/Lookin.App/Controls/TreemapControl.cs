using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Lookin.Core.Models;

namespace Lookin.App.Controls;

public class TreemapControl : FrameworkElement
{
    public static readonly DependencyProperty ScanResultProperty =
        DependencyProperty.Register(
            nameof(ScanResult),
            typeof(ScanResult),
            typeof(TreemapControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnDataChanged));

    public static readonly DependencyProperty CurrentDirectoryIndexProperty =
        DependencyProperty.Register(
            nameof(CurrentDirectoryIndex),
            typeof(int),
            typeof(TreemapControl),
            new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender, OnDataChanged));

    public static readonly DependencyProperty SelectedNodeIndexProperty =
        DependencyProperty.Register(
            nameof(SelectedNodeIndex),
            typeof(int?),
            typeof(TreemapControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnSelectionChanged));

    public static readonly DependencyProperty IsLogicalSizeProperty =
        DependencyProperty.Register(
            nameof(IsLogicalSize),
            typeof(bool),
            typeof(TreemapControl),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, OnDataChanged));

    public ScanResult? ScanResult
    {
        get => (ScanResult?)GetValue(ScanResultProperty);
        set => SetValue(ScanResultProperty, value);
    }

    public int CurrentDirectoryIndex
    {
        get => (int)GetValue(CurrentDirectoryIndexProperty);
        set => SetValue(CurrentDirectoryIndexProperty, value);
    }

    public int? SelectedNodeIndex
    {
        get => (int?)GetValue(SelectedNodeIndexProperty);
        set => SetValue(SelectedNodeIndexProperty, value);
    }

    public bool IsLogicalSize
    {
        get => (bool)GetValue(IsLogicalSizeProperty);
        set => SetValue(IsLogicalSizeProperty, value);
    }

    public event EventHandler<int>? NodeSelected;
    public event EventHandler<int>? NodeDrillDown;
    public event EventHandler<int>? OpenInExplorerRequested;
    public event EventHandler<int>? CopyPathRequested;
    public event EventHandler<int>? MoveToRecycleBinRequested;

    private readonly VisualCollection _visuals;
    private readonly DrawingVisual _treemapVisual = new();
    private readonly DrawingVisual _selectionVisual = new();
    private readonly List<TreemapLayoutItem<int>> _layoutItems = new();
    private readonly ToolTip _richToolTip = new();
    private readonly TextBlock _toolTipTitle = new();
    private readonly TextBlock _toolTipDetails = new();
    private readonly TextBlock _toolTipBadges = new();

    private int? _hoveredNodeIndex;
    private static readonly Dictionary<FileCategory, Brush> BrushCache = new();
    private static readonly Pen BorderPen;
    private static readonly Pen HoverPen;
    private static readonly Pen SelectionPen;
    private static readonly Typeface LabelTypeface = new(new FontFamily("Segoe UI Variable Display, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface SubLabelTypeface = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    static TreemapControl()
    {
        BorderPen = new Pen(new SolidColorBrush(Color.FromArgb(40, 0, 0, 0)), 1.0);
        BorderPen.Freeze();

        HoverPen = new Pen(new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)), 1.5);
        HoverPen.Freeze();

        SelectionPen = new Pen(new SolidColorBrush(Color.FromRgb(96, 205, 255)), 2.0); // Windows 11 Accent
        SelectionPen.Freeze();
    }

    public TreemapControl()
    {
        _visuals = new VisualCollection(this)
        {
            _treemapVisual,
            _selectionVisual
        };

        ClipToBounds = true;
        Focusable = true;

        SetupToolTip();
        SetupContextMenu();

        Loaded += (_, _) => InvalidateVisualTree();
        SizeChanged += (_, _) => InvalidateVisualTree();
    }

    private void SetupToolTip()
    {
        _richToolTip.Background = new SolidColorBrush(Color.FromRgb(32, 32, 32));
        _richToolTip.BorderBrush = new SolidColorBrush(Color.FromRgb(60, 60, 60));
        _richToolTip.BorderThickness = new Thickness(1);
        _richToolTip.Padding = new Thickness(10, 8, 10, 8);

        var stack = new StackPanel { MaxWidth = 400 };
        _toolTipTitle.FontWeight = FontWeights.SemiBold;
        _toolTipTitle.FontSize = 13;
        _toolTipTitle.Foreground = Brushes.White;
        _toolTipTitle.TextWrapping = TextWrapping.Wrap;

        _toolTipDetails.FontSize = 12;
        _toolTipDetails.Foreground = new SolidColorBrush(Color.FromRgb(200, 200, 200));
        _toolTipDetails.Margin = new Thickness(0, 4, 0, 4);

        _toolTipBadges.FontSize = 11;
        _toolTipBadges.Foreground = new SolidColorBrush(Color.FromRgb(96, 205, 255));
        _toolTipBadges.FontWeight = FontWeights.Medium;

        stack.Children.Add(_toolTipTitle);
        stack.Children.Add(_toolTipDetails);
        stack.Children.Add(_toolTipBadges);
        _richToolTip.Content = stack;
        ToolTip = _richToolTip;
        _richToolTip.IsOpen = false;
    }

    private void SetupContextMenu()
    {
        var menu = new ContextMenu();

        var mnuOpen = new MenuItem { Header = "Abrir no Explorador de Arquivos" };
        mnuOpen.Click += (_, _) =>
        {
            if (SelectedNodeIndex.HasValue)
                OpenInExplorerRequested?.Invoke(this, SelectedNodeIndex.Value);
        };

        var mnuCopy = new MenuItem { Header = "Copiar Caminho Completo" };
        mnuCopy.Click += (_, _) =>
        {
            if (SelectedNodeIndex.HasValue)
                CopyPathRequested?.Invoke(this, SelectedNodeIndex.Value);
        };

        var mnuDelete = new MenuItem { Header = "Mover para a Lixeira" };
        mnuDelete.Click += (_, _) =>
        {
            if (SelectedNodeIndex.HasValue)
                MoveToRecycleBinRequested?.Invoke(this, SelectedNodeIndex.Value);
        };

        menu.Items.Add(mnuOpen);
        menu.Items.Add(mnuCopy);
        menu.Items.Add(new Separator());
        menu.Items.Add(mnuDelete);

        ContextMenu = menu;
    }

    protected override int VisualChildrenCount => _visuals.Count;

    protected override Visual GetVisualChild(int index) => _visuals[index];

    private static void OnDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TreemapControl ctrl)
        {
            ctrl.InvalidateVisualTree();
        }
    }

    private static void OnSelectionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TreemapControl ctrl)
        {
            ctrl.RenderSelection();
        }
    }

    public void InvalidateVisualTree()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0 || ScanResult == null || ScanResult.Nodes.Length == 0)
        {
            using var dc = _treemapVisual.RenderOpen();
            // Clear
            _layoutItems.Clear();
            RenderSelection();
            return;
        }

        int parentIdx = CurrentDirectoryIndex;
        if (parentIdx < 0 || parentIdx >= ScanResult.Nodes.Length)
            parentIdx = 0;

        var children = ScanResult.GetChildren(parentIdx, sortBySizeDesc: true);
        if (children.Count == 0)
        {
            // If the folder has no children, display the parent itself as single block
            children.Add(parentIdx);
        }

        bool logical = IsLogicalSize;
        double Selector(int idx)
        {
            ref readonly var node = ref ScanResult.GetNode(idx);
            long sz = logical ? node.LogicalSize : node.SizeOnDisk;
            return sz > 0 ? sz : 1.0;
        }

        var bounds = new Rect(0, 0, ActualWidth, ActualHeight);
        var layout = SquarifiedTreemapLayout.ComputeLayout(children, Selector, bounds);

        _layoutItems.Clear();
        _layoutItems.AddRange(layout);

        RenderTreemap();
        RenderSelection();
    }

    private void RenderTreemap()
    {
        using var dc = _treemapVisual.RenderOpen();
        if (ScanResult == null) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        double pixelsPerDip = dpi.PixelsPerDip;

        foreach (var item in _layoutItems)
        {
            var rect = item.Rect;
            if (rect.Width < 1 || rect.Height < 1)
                continue;

            int nodeIndex = item.Item;
            ref readonly var node = ref ScanResult.GetNode(nodeIndex);

            var brush = GetBrushForCategory(node.Category);
            dc.DrawRectangle(brush, BorderPen, rect);

            // Draw text if enough space
            if (rect.Width > 50 && rect.Height > 24)
            {
                string name = node.Name;
                if (string.IsNullOrEmpty(name) && nodeIndex == 0)
                    name = ScanResult.RootPath;

                long sz = IsLogicalSize ? node.LogicalSize : node.SizeOnDisk;
                string sizeStr = ByteFormatter.Format(sz);

                var ftName = new FormattedText(
                    name,
                    CultureInfo.CurrentUICulture,
                    System.Windows.FlowDirection.LeftToRight,
                    LabelTypeface,
                    rect.Height > 45 ? 12 : 11,
                    Brushes.White,
                    pixelsPerDip)
                {
                    MaxTextWidth = Math.Max(10, rect.Width - 8),
                    MaxTextHeight = Math.Max(10, rect.Height / 2),
                    Trimming = TextTrimming.CharacterEllipsis
                };

                dc.DrawText(ftName, new Point(rect.X + 4, rect.Y + 3));

                if (rect.Height > 42)
                {
                    var ftSize = new FormattedText(
                        sizeStr,
                        CultureInfo.CurrentUICulture,
                        System.Windows.FlowDirection.LeftToRight,
                        SubLabelTypeface,
                        10,
                        new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)),
                        pixelsPerDip)
                    {
                        MaxTextWidth = Math.Max(10, rect.Width - 8),
                        MaxTextHeight = 16,
                        Trimming = TextTrimming.CharacterEllipsis
                    };

                    dc.DrawText(ftSize, new Point(rect.X + 4, rect.Y + 3 + ftName.Height));
                }
            }
        }
    }

    private void RenderSelection()
    {
        using var dc = _selectionVisual.RenderOpen();
        if (ScanResult == null) return;

        // Render hover
        if (_hoveredNodeIndex.HasValue && _hoveredNodeIndex != SelectedNodeIndex)
        {
            var hovered = _layoutItems.FirstOrDefault(x => x.Item == _hoveredNodeIndex.Value);
            if (hovered != null && hovered.Rect.Width > 2 && hovered.Rect.Height > 2)
            {
                dc.DrawRectangle(null, HoverPen, hovered.Rect);
            }
        }

        // Render selection
        if (SelectedNodeIndex.HasValue)
        {
            var selected = _layoutItems.FirstOrDefault(x => x.Item == SelectedNodeIndex.Value);
            if (selected != null && selected.Rect.Width > 2 && selected.Rect.Height > 2)
            {
                var fill = new SolidColorBrush(Color.FromArgb(40, 96, 205, 255));
                dc.DrawRectangle(fill, SelectionPen, selected.Rect);
            }
        }
    }

    private static Brush GetBrushForCategory(FileCategory category)
    {
        if (BrushCache.TryGetValue(category, out var cached))
            return cached;

        var meta = CategoryClassifier.GetMetadata(category);
        Color color = ParseHexColor(meta.ColorHex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        BrushCache[category] = brush;
        return brush;
    }

    private static Color ParseHexColor(string hex)
    {
        try
        {
            hex = hex.TrimStart('#');
            if (hex.Length == 6)
            {
                byte r = byte.Parse(hex[..2], NumberStyles.HexNumber);
                byte g = byte.Parse(hex[2..4], NumberStyles.HexNumber);
                byte b = byte.Parse(hex[4..6], NumberStyles.HexNumber);
                return Color.FromRgb(r, g, b);
            }
        }
        catch { }
        return Color.FromRgb(100, 116, 139);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Point pos = e.GetPosition(this);
        int? hit = HitTestNode(pos);

        if (hit != _hoveredNodeIndex)
        {
            _hoveredNodeIndex = hit;
            RenderSelection();

            if (hit.HasValue && ScanResult != null)
            {
                UpdateToolTip(hit.Value);
                _richToolTip.IsOpen = true;
            }
            else
            {
                _richToolTip.IsOpen = false;
            }
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hoveredNodeIndex = null;
        _richToolTip.IsOpen = false;
        RenderSelection();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        Point pos = e.GetPosition(this);
        int? hit = HitTestNode(pos);

        if (hit.HasValue)
        {
            SelectedNodeIndex = hit.Value;
            NodeSelected?.Invoke(this, hit.Value);

            if (e.ClickCount == 2 && ScanResult != null)
            {
                ref readonly var node = ref ScanResult.GetNode(hit.Value);
                if (node.IsDirectory)
                {
                    CurrentDirectoryIndex = hit.Value;
                    NodeDrillDown?.Invoke(this, hit.Value);
                }
            }
        }
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        Point pos = e.GetPosition(this);
        int? hit = HitTestNode(pos);
        if (hit.HasValue)
        {
            SelectedNodeIndex = hit.Value;
            NodeSelected?.Invoke(this, hit.Value);
        }
    }

    private int? HitTestNode(Point pos)
    {
        for (int i = _layoutItems.Count - 1; i >= 0; i--)
        {
            if (_layoutItems[i].Rect.Contains(pos))
                return _layoutItems[i].Item;
        }
        return null;
    }

    private void UpdateToolTip(int nodeIndex)
    {
        if (ScanResult == null || nodeIndex < 0 || nodeIndex >= ScanResult.Nodes.Length)
            return;

        ref readonly var node = ref ScanResult.GetNode(nodeIndex);
        string name = string.IsNullOrEmpty(node.Name) ? ScanResult.RootPath : node.Name;
        string fullPath = ScanResult.GetFullPath(nodeIndex);
        var meta = CategoryClassifier.GetMetadata(node.Category);

        _toolTipTitle.Text = name;

        string onDisk = ByteFormatter.Format(node.SizeOnDisk);
        string logical = ByteFormatter.Format(node.LogicalSize);
        var modDate = new DateTimeOffset(node.ModifiedUtcTicks, TimeSpan.Zero).ToLocalTime();

        string details = $"Caminho: {fullPath}\n" +
                         $"Categoria: {meta.DisplayName}\n" +
                         $"Em Disco: {onDisk} | Lógico: {logical}\n" +
                         $"Modificado em: {modDate:dd/MM/yyyy HH:mm}";

        if (node.IsDirectory)
        {
            details += $"\nContém: {node.FileCount:N0} arquivos, {node.FolderCount:N0} pastas";
        }

        _toolTipDetails.Text = details;

        var badges = new List<string>();
        if (node.IsCloudPlaceholder) badges.Add("☁ Nuvem (OneDrive)");
        if (node.IsCompressed) badges.Add("🗜 Comprimido NTFS/WOF");
        if (node.IsSparse) badges.Add("⚡ Esparso");
        if (node.IsProtected) badges.Add("🔒 Protegido Sistema");

        _toolTipBadges.Text = badges.Count > 0 ? string.Join(" • ", badges) : string.Empty;
        _toolTipBadges.Visibility = badges.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
