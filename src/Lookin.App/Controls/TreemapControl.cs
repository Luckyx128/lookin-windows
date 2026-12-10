using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Lookin.App.Services;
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
    private static readonly Pen SelectionOuterPen;
    private static readonly Brush SelectionFill;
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

        // Os blocos já são tons do destaque: a seleção usa contorno duplo (escuro + claro),
        // visível sobre qualquer tom e com qualquer cor de destaque.
        SelectionPen = new Pen(new SolidColorBrush(Color.FromRgb(0xF5, 0xF5, 0xF5)), 2.0);
        SelectionPen.Freeze();
        SelectionOuterPen = new Pen(new SolidColorBrush(Color.FromRgb(0x0C, 0x0C, 0x0C)), 4.0);
        SelectionOuterPen.Freeze();
        SelectionFill = new SolidColorBrush(Color.FromArgb(36, 255, 255, 255));
        SelectionFill.Freeze();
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

        Loaded += (_, _) =>
        {
            ThemeService.AccentChanged -= OnAccentChanged;
            ThemeService.AccentChanged += OnAccentChanged;
            InvalidateVisualTree();
        };
        Unloaded += (_, _) => ThemeService.AccentChanged -= OnAccentChanged;
        SizeChanged += (_, _) => InvalidateVisualTree();
    }

    private void SetupToolTip()
    {
        _richToolTip.Background = new SolidColorBrush(Color.FromRgb(0x1A, 0x1A, 0x1A));
        _richToolTip.BorderBrush = new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x2C));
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
        _toolTipBadges.SetResourceReference(TextBlock.ForegroundProperty, "LkAccentBrush");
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
            var (labelBrush, subLabelBrush) = GetLabelBrushes(brush.Color);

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
                    labelBrush,
                    pixelsPerDip)
                {
                    MaxTextWidth = Math.Max(10, rect.Width - 8),
                    MaxTextHeight = Math.Max(10, rect.Height / 2),
                    Trimming = TextTrimming.CharacterEllipsis
                };

                // Ancora o texto em pixels inteiros: posições fracionárias do layout borram os glifos
                double textX = SnapToPixel(rect.X + 4, dpi.DpiScaleX);
                double textY = SnapToPixel(rect.Y + 3, dpi.DpiScaleY);
                dc.DrawText(ftName, new Point(textX, textY));

                if (rect.Height > 42)
                {
                    var ftSize = new FormattedText(
                        sizeStr,
                        CultureInfo.CurrentUICulture,
                        System.Windows.FlowDirection.LeftToRight,
                        SubLabelTypeface,
                        10,
                        subLabelBrush,
                        pixelsPerDip)
                    {
                        MaxTextWidth = Math.Max(10, rect.Width - 8),
                        MaxTextHeight = 16,
                        Trimming = TextTrimming.CharacterEllipsis
                    };

                    dc.DrawText(ftSize, new Point(textX, SnapToPixel(textY + ftName.Height, dpi.DpiScaleY)));
                }
            }
        }
    }

    private static double SnapToPixel(double value, double dpiScale) =>
        Math.Round(value * dpiScale) / dpiScale;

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
                var r = selected.Rect;
                r.Inflate(-1, -1);
                dc.DrawRectangle(SelectionFill, SelectionOuterPen, r);
                dc.DrawRectangle(null, SelectionPen, r);
            }
        }
    }

    private void OnAccentChanged()
    {
        RenderTreemap();
        RenderSelection();
    }

    // Tema monocromático: cada categoria é um tom da cor de destaque (ver ThemeService)
    private static SolidColorBrush GetBrushForCategory(FileCategory category) =>
        ThemeService.GetCategoryBrush(category);

    // Texto legível sobre o tom do bloco: claro em tons escuros, escuro em tons claros
    private static readonly Dictionary<Color, (Brush Main, Brush Sub)> LabelBrushCache = new();

    private static (Brush Main, Brush Sub) GetLabelBrushes(Color background)
    {
        if (LabelBrushCache.TryGetValue(background, out var cached))
            return cached;

        var fg = ThemeService.GetReadableForeground(background);
        var pair = (
            (Brush)ThemeService.CreateFrozenBrush(fg),
            (Brush)ThemeService.CreateFrozenBrush(Color.FromArgb(190, fg.R, fg.G, fg.B)));
        LabelBrushCache[background] = pair;
        return pair;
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
        if (node.IsCloudPlaceholder) badges.Add("Nuvem (OneDrive)");
        if (node.IsCompressed) badges.Add("Comprimido NTFS/WOF");
        if (node.IsSparse) badges.Add("Esparso");
        if (node.IsProtected) badges.Add("Protegido Sistema");

        _toolTipBadges.Text = badges.Count > 0 ? string.Join(" • ", badges) : string.Empty;
        _toolTipBadges.Visibility = badges.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
