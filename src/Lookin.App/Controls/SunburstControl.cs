using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Lookin.App.Services;
using Lookin.Core.Models;

namespace Lookin.App.Controls;

/// <summary>
/// Gráfico de anéis (sunburst) da pasta atual: o centro é a pasta, cada anel é um nível de
/// subpastas e o ângulo de cada fatia é proporcional ao tamanho. As fatias usam a cor real da
/// categoria (ThemeService.GetCategoryColorBrush), não os tons monocromáticos do resto do app. Mesma API do TreemapControl
/// (propriedades e eventos), para a página trocar um pelo outro sem outras mudanças.
/// Clique seleciona, duplo clique numa pasta entra nela, clique no centro volta um nível.
/// </summary>
public class SunburstControl : FrameworkElement
{
    public static readonly DependencyProperty ScanResultProperty =
        DependencyProperty.Register(nameof(ScanResult), typeof(ScanResult), typeof(SunburstControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnDataChanged));

    public static readonly DependencyProperty CurrentDirectoryIndexProperty =
        DependencyProperty.Register(nameof(CurrentDirectoryIndex), typeof(int), typeof(SunburstControl),
            new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender, OnDataChanged));

    public static readonly DependencyProperty SelectedNodeIndexProperty =
        DependencyProperty.Register(nameof(SelectedNodeIndex), typeof(int?), typeof(SunburstControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnSelectionChanged));

    public static readonly DependencyProperty IsLogicalSizeProperty =
        DependencyProperty.Register(nameof(IsLogicalSize), typeof(bool), typeof(SunburstControl),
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

    /// <summary>Quantos anéis (níveis de profundidade) são desenhados a partir da pasta atual.</summary>
    private const int MaxDepth = 4;
    /// <summary>Fatias menores que isso (em graus) não são desenhadas nem expandidas.</summary>
    private const double MinSweepDeg = 0.6;
    private const int MaxSegments = 6000;

    private readonly record struct Segment(int Node, int Depth, double StartDeg, double SweepDeg);

    private readonly VisualCollection _visuals;
    private readonly DrawingVisual _chartVisual = new();
    private readonly DrawingVisual _overlayVisual = new();
    private readonly List<Segment> _segments = new();
    private readonly ToolTip _richToolTip = new();
    private readonly TextBlock _toolTipTitle = new();
    private readonly TextBlock _toolTipDetails = new();
    private readonly TextBlock _toolTipBadges = new();

    private Point _center;
    private double _innerRadius;
    private double _ringWidth;
    private long _rootSize = 1;
    private int? _hoveredNodeIndex;

    private static readonly Typeface CenterTypeface = new(new FontFamily("Segoe UI Variable Display, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface CenterSubTypeface = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    public SunburstControl()
    {
        _visuals = new VisualCollection(this) { _chartVisual, _overlayVisual };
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

    protected override int VisualChildrenCount => _visuals.Count;
    protected override Visual GetVisualChild(int index) => _visuals[index];

    private static void OnDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SunburstControl c) c.InvalidateVisualTree();
    }

    private static void OnSelectionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SunburstControl c) c.RenderOverlay();
    }

    private void OnAccentChanged()
    {
        RenderChart();
        RenderOverlay();
    }

    // ───────────────────────────── layout ─────────────────────────────

    private long SizeOf(int idx)
    {
        ref readonly var n = ref ScanResult!.GetNode(idx);
        return IsLogicalSize ? n.LogicalSize : n.SizeOnDisk;
    }

    private int RootIndex
    {
        get
        {
            int idx = CurrentDirectoryIndex;
            return ScanResult == null || idx < 0 || idx >= ScanResult.Nodes.Length ? 0 : idx;
        }
    }

    public void InvalidateVisualTree()
    {
        _segments.Clear();
        if (ActualWidth <= 0 || ActualHeight <= 0 || ScanResult == null || ScanResult.Nodes.Length == 0)
        {
            using (_chartVisual.RenderOpen()) { }
            RenderOverlay();
            return;
        }

        double radius = Math.Max(10, Math.Min(ActualWidth, ActualHeight) / 2 - 16);
        _center = new Point(ActualWidth / 2, ActualHeight / 2);
        _innerRadius = radius * 0.27;
        _ringWidth = (radius - _innerRadius) / MaxDepth;

        int root = RootIndex;
        _rootSize = Math.Max(1, SizeOf(root));
        AddChildren(root, 1, 0, 360, _rootSize);

        RenderChart();
        RenderOverlay();
    }

    /// <summary>Distribui os filhos de <paramref name="parent"/> no arco [start, start+sweep], proporcional ao tamanho.</summary>
    private void AddChildren(int parent, int depth, double startDeg, double sweepDeg, long parentSize)
    {
        if (depth > MaxDepth || _segments.Count >= MaxSegments || parentSize <= 0)
            return;

        double angle = startDeg;
        foreach (int child in ScanResult!.GetChildren(parent, sortBySizeDesc: true))
        {
            long size = SizeOf(child);
            if (size <= 0) continue;

            double sweep = sweepDeg * size / parentSize;
            if (sweep < MinSweepDeg) break; // ordenado por tamanho: os seguintes são menores ainda

            _segments.Add(new Segment(child, depth, angle, sweep));
            if (ScanResult.GetNode(child).IsDirectory)
                AddChildren(child, depth + 1, angle, sweep, size);

            angle += sweep;
            if (_segments.Count >= MaxSegments) return;
        }
    }

    // ───────────────────────────── desenho ─────────────────────────────

    private Brush ResourceBrush(string key, Color fallback) =>
        TryFindResource(key) as Brush ?? ThemeService.CreateFrozenBrush(fallback);

    private Geometry SegmentGeometry(Segment s, double inset = 0)
    {
        double r0 = _innerRadius + (s.Depth - 1) * _ringWidth + inset;
        double r1 = _innerRadius + s.Depth * _ringWidth - inset;
        return AnnularSector(_center, r0, r1, s.StartDeg, s.SweepDeg);
    }

    private static Point Polar(Point c, double r, double deg)
    {
        double a = (deg - 90) * Math.PI / 180; // 0° no topo, sentido horário
        return new Point(c.X + r * Math.Cos(a), c.Y + r * Math.Sin(a));
    }

    private static Geometry AnnularSector(Point c, double r0, double r1, double startDeg, double sweepDeg)
    {
        if (sweepDeg >= 359.99)
        {
            // Anel completo: dois círculos com preenchimento EvenOdd
            var ring = new GeometryGroup { FillRule = FillRule.EvenOdd };
            ring.Children.Add(new EllipseGeometry(c, r1, r1));
            ring.Children.Add(new EllipseGeometry(c, r0, r0));
            ring.Freeze();
            return ring;
        }

        double endDeg = startDeg + sweepDeg;
        bool large = sweepDeg > 180;
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(Polar(c, r0, startDeg), true, true);
            ctx.LineTo(Polar(c, r1, startDeg), true, false);
            ctx.ArcTo(Polar(c, r1, endDeg), new System.Windows.Size(r1, r1), 0, large, SweepDirection.Clockwise, true, false);
            ctx.LineTo(Polar(c, r0, endDeg), true, false);
            ctx.ArcTo(Polar(c, r0, startDeg), new System.Windows.Size(r0, r0), 0, large, SweepDirection.Counterclockwise, true, false);
        }
        g.Freeze();
        return g;
    }

    private void RenderChart()
    {
        using var dc = _chartVisual.RenderOpen();
        if (ScanResult == null || _segments.Count == 0 && ScanResult.Nodes.Length == 0) return;

        var surface = ResourceBrush("LkSurface0Brush", Color.FromRgb(0x12, 0x12, 0x12));
        var separator = new Pen(surface, 1.25);
        separator.Freeze();
        var baseColor = surface is SolidColorBrush sb ? sb.Color : Color.FromRgb(0x12, 0x12, 0x12);

        foreach (var s in _segments)
        {
            // Cor real da categoria (a lista ao lado usa a mesma); anéis externos levemente mais escuros
            var category = ThemeService.GetCategoryColorBrush(ScanResult.GetNode(s.Node).Category).Color;
            var color = ThemeService.Mix(category, baseColor, (s.Depth - 1) * 0.13);
            dc.DrawGeometry(ThemeService.CreateFrozenBrush(color), separator, SegmentGeometry(s));
        }
    }

    private void RenderOverlay()
    {
        using var dc = _overlayVisual.RenderOpen();
        if (ScanResult == null || ScanResult.Nodes.Length == 0 || ActualWidth <= 0) return;

        // Centro: a pasta atual (ou a fatia sob o mouse) com nome, tamanho e fração da pasta
        var bg = ResourceBrush("LkBgBrush", Color.FromRgb(0x0C, 0x0C, 0x0C));
        var border = new Pen(ResourceBrush("LkBorderBrush", Color.FromRgb(0x2C, 0x2C, 0x2C)), 1);
        border.Freeze();
        bool centerHover = _hoveredNodeIndex == -1;
        dc.DrawEllipse(centerHover ? ResourceBrush("LkSurface1Brush", Color.FromRgb(0x1A, 0x1A, 0x1A)) : bg,
            border, _center, _innerRadius - 3, _innerRadius - 3);

        int shown = _hoveredNodeIndex is int h && h >= 0 ? h : SelectedNodeIndex ?? RootIndex;
        if (shown < 0 || shown >= ScanResult.Nodes.Length) shown = RootIndex;
        DrawCenterText(dc, shown);

        var hoverPen = new Pen(ResourceBrush("LkTextPrimaryBrush", Colors.White), 1.5);
        hoverPen.Freeze();
        if (_hoveredNodeIndex is int hov && hov >= 0 && hov != SelectedNodeIndex && FindSegment(hov) is Segment hs)
            dc.DrawGeometry(null, hoverPen, SegmentGeometry(hs, 0.75));

        if (SelectedNodeIndex is int sel && FindSegment(sel) is Segment ss)
        {
            var outer = new Pen(bg, 4); outer.Freeze();
            var inner = new Pen(ResourceBrush("LkTextPrimaryBrush", Colors.White), 2); inner.Freeze();
            var geo = SegmentGeometry(ss, 1.5);
            dc.DrawGeometry(ThemeService.CreateFrozenBrush(Color.FromArgb(40, 255, 255, 255)), outer, geo);
            dc.DrawGeometry(null, inner, geo);
        }
    }

    private void DrawCenterText(DrawingContext dc, int nodeIndex)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        ref readonly var node = ref ScanResult!.GetNode(nodeIndex);
        string name = string.IsNullOrEmpty(node.Name) ? ScanResult.RootPath : node.Name;
        long size = SizeOf(nodeIndex);
        double pct = nodeIndex == RootIndex ? 100 : 100.0 * size / _rootSize;

        double maxW = Math.Max(20, _innerRadius * 1.6);
        var primary = ResourceBrush("LkTextPrimaryBrush", Colors.White);
        var secondary = ResourceBrush("LkTextSecondaryBrush", Color.FromRgb(0xA3, 0xA3, 0xA3));

        FormattedText Text(string s, Typeface tf, double size, Brush b) =>
            new(s, CultureInfo.CurrentUICulture, System.Windows.FlowDirection.LeftToRight, tf, size, b, dpi.PixelsPerDip)
            {
                MaxTextWidth = maxW,
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis,
                TextAlignment = TextAlignment.Center,
            };

        double big = Math.Clamp(_innerRadius / 4.2, 12, 22);
        var ftSize = Text(ByteFormatter.Format(size), CenterTypeface, big, primary);
        var ftName = Text(name, CenterSubTypeface, Math.Clamp(big * 0.62, 11, 14), secondary);
        var ftPct = Text(pct >= 99.95 ? "pasta atual" : $"{pct:0.#}% da pasta", CenterSubTypeface, 11, secondary);

        double total = ftName.Height + ftSize.Height + ftPct.Height;
        double x = Snap(_center.X - maxW / 2, dpi.DpiScaleX);
        double y = Snap(_center.Y - total / 2, dpi.DpiScaleY);
        dc.DrawText(ftName, new Point(x, y));
        dc.DrawText(ftSize, new Point(x, Snap(y + ftName.Height, dpi.DpiScaleY)));
        dc.DrawText(ftPct, new Point(x, Snap(y + ftName.Height + ftSize.Height, dpi.DpiScaleY)));
    }

    private static double Snap(double v, double scale) => Math.Round(v * scale) / scale;

    private Segment? FindSegment(int node)
    {
        foreach (var s in _segments)
            if (s.Node == node) return s;
        return null;
    }

    // ───────────────────────────── interação ─────────────────────────────

    /// <summary>Índice do nó sob o ponto; -1 para o círculo central; null para fora do gráfico.</summary>
    private int? HitTest(Point p)
    {
        if (_segments.Count == 0 && ScanResult == null) return null;
        double dx = p.X - _center.X, dy = p.Y - _center.Y;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < _innerRadius) return -1;

        int depth = (int)((dist - _innerRadius) / _ringWidth) + 1;
        if (depth > MaxDepth) return null;

        double deg = Math.Atan2(dy, dx) * 180 / Math.PI + 90;
        if (deg < 0) deg += 360;

        foreach (var s in _segments)
            if (s.Depth == depth && deg >= s.StartDeg && deg < s.StartDeg + s.SweepDeg)
                return s.Node;
        return null;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int? hit = HitTest(e.GetPosition(this));
        Cursor = hit.HasValue && (hit != -1 || RootIndex != 0) ? System.Windows.Input.Cursors.Hand : null;
        if (hit == _hoveredNodeIndex) return;

        _hoveredNodeIndex = hit;
        RenderOverlay();
        if (hit is int idx && idx >= 0 && ScanResult != null)
        {
            UpdateToolTip(idx);
            _richToolTip.IsOpen = true;
        }
        else
        {
            _richToolTip.IsOpen = false;
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hoveredNodeIndex = null;
        _richToolTip.IsOpen = false;
        RenderOverlay();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        if (ScanResult == null) return;
        int? hit = HitTest(e.GetPosition(this));

        if (hit == -1)
        {
            // Centro: volta para a pasta de cima
            int root = RootIndex;
            if (root != 0)
            {
                int parent = ScanResult.GetNode(root).ParentIndex;
                if (parent >= 0 && parent < ScanResult.Nodes.Length)
                {
                    CurrentDirectoryIndex = parent;
                    NodeDrillDown?.Invoke(this, parent);
                }
            }
            return;
        }

        if (hit is not int idx) return;
        SelectedNodeIndex = idx;
        NodeSelected?.Invoke(this, idx);

        if (e.ClickCount == 2 && ScanResult.GetNode(idx).IsDirectory)
        {
            CurrentDirectoryIndex = idx;
            NodeDrillDown?.Invoke(this, idx);
        }
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        if (HitTest(e.GetPosition(this)) is int idx && idx >= 0)
        {
            SelectedNodeIndex = idx;
            NodeSelected?.Invoke(this, idx);
        }
    }

    // ───────────────────────── tooltip e menu (iguais ao treemap) ─────────────────────────

    private void SetupToolTip()
    {
        _richToolTip.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "LkSurface1Brush");
        _richToolTip.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, "LkBorderBrush");
        _richToolTip.BorderThickness = new Thickness(1);
        _richToolTip.Padding = new Thickness(10, 8, 10, 8);

        var stack = new StackPanel { MaxWidth = 400 };
        _toolTipTitle.FontWeight = FontWeights.SemiBold;
        _toolTipTitle.FontSize = 13;
        _toolTipTitle.SetResourceReference(TextBlock.ForegroundProperty, "LkTextPrimaryBrush");
        _toolTipTitle.TextWrapping = TextWrapping.Wrap;

        _toolTipDetails.FontSize = 12;
        _toolTipDetails.SetResourceReference(TextBlock.ForegroundProperty, "LkTextBodyBrush");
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
        mnuOpen.Click += (_, _) => { if (SelectedNodeIndex is int i) OpenInExplorerRequested?.Invoke(this, i); };
        var mnuCopy = new MenuItem { Header = "Copiar Caminho Completo" };
        mnuCopy.Click += (_, _) => { if (SelectedNodeIndex is int i) CopyPathRequested?.Invoke(this, i); };
        var mnuDelete = new MenuItem { Header = "Mover para a Lixeira" };
        mnuDelete.Click += (_, _) => { if (SelectedNodeIndex is int i) MoveToRecycleBinRequested?.Invoke(this, i); };

        menu.Items.Add(mnuOpen);
        menu.Items.Add(mnuCopy);
        menu.Items.Add(new Separator());
        menu.Items.Add(mnuDelete);
        ContextMenu = menu;
    }

    private void UpdateToolTip(int nodeIndex)
    {
        if (ScanResult == null || nodeIndex < 0 || nodeIndex >= ScanResult.Nodes.Length) return;

        ref readonly var node = ref ScanResult.GetNode(nodeIndex);
        string name = string.IsNullOrEmpty(node.Name) ? ScanResult.RootPath : node.Name;
        var meta = CategoryClassifier.GetMetadata(node.Category);
        var modDate = new DateTimeOffset(node.ModifiedUtcTicks, TimeSpan.Zero).ToLocalTime();

        _toolTipTitle.Text = name;
        string details = $"Caminho: {ScanResult.GetFullPath(nodeIndex)}\n" +
                         $"Categoria: {meta.DisplayName}\n" +
                         $"Em Disco: {ByteFormatter.Format(node.SizeOnDisk)} | Lógico: {ByteFormatter.Format(node.LogicalSize)}\n" +
                         $"Modificado em: {modDate:dd/MM/yyyy HH:mm}";
        if (node.IsDirectory)
            details += $"\nContém: {node.FileCount:N0} arquivos, {node.FolderCount:N0} pastas";
        _toolTipDetails.Text = details;

        var badges = new List<string>();
        if (node.IsCloudPlaceholder) badges.Add("Nuvem (OneDrive)");
        if (node.IsCompressed) badges.Add("Comprimido NTFS/WOF");
        if (node.IsSparse) badges.Add("Esparso");
        if (node.IsProtected) badges.Add("Protegido Sistema");
        _toolTipBadges.Text = string.Join(" • ", badges);
        _toolTipBadges.Visibility = badges.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
