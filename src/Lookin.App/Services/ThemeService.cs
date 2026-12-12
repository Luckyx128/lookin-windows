using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Lookin.Core.Models;
using Wpf.Ui.Appearance;

namespace Lookin.App.Services;

/// <summary>Uma opção de cor de destaque exibida em Configurações.</summary>
public sealed record AccentOption(string Name, string Hex);

/// <summary>
/// Tema monocromático do Lookin: uma base de cinzas neutros (fixa, em Themes/LookinPalette.xaml)
/// e uma única cor de destaque, escolhida pelo usuário e aplicada em tempo real.
/// Tudo o que precisa de variação (categorias do treemap, severidade) vira tons dessa mesma cor.
/// </summary>
public static class ThemeService
{
    public const string DefaultAccentHex = "#FFFFFF";

    public static IReadOnlyList<AccentOption> AccentOptions { get; } =
    [
        new("Branco", "#FFFFFF"),
        new("Azul", "#4CC2FF"),
        new("Verde", "#4ADE80"),
        new("Âmbar", "#FBBF24"),
        new("Laranja", "#FB923C"),
        new("Vermelho", "#F87171"),
        new("Rosa", "#F472B6"),
        new("Violeta", "#A78BFA"),
    ];

    // Base neutra sobre a qual os tons do destaque são misturados (mesma cor dos cards).
    private static readonly Color ShadeBase = Color.FromRgb(0x1A, 0x1A, 0x1A);

    // Intensidade de cada categoria na escala do destaque (0 = base, 1 = destaque puro).
    // Valores intercalados para que categorias vizinhas no treemap se distingam.
    private static readonly Dictionary<FileCategory, double> CategoryIntensity = new()
    {
        [FileCategory.Other] = 0.22,
        [FileCategory.System] = 0.30,
        [FileCategory.InstallersAndImages] = 0.38,
        [FileCategory.Audio] = 0.44,
        [FileCategory.Documents] = 0.52,
        [FileCategory.PhotosAndImages] = 0.60,
        [FileCategory.AppsAndGames] = 0.66,
        [FileCategory.DevAndCaches] = 0.74,
        [FileCategory.Videos] = 0.82,
        [FileCategory.BackupsAndVms] = 0.92,
    };

    private static readonly Dictionary<FileCategory, SolidColorBrush> CategoryBrushes = new();

    public static Color Accent { get; private set; } = ParseColor(DefaultAccentHex);

    public static string AccentHex { get; private set; } = DefaultAccentHex;

    /// <summary>Disparado após a troca da cor de destaque (para controles desenhados em código, como o treemap).</summary>
    public static event Action? AccentChanged;

    public static void ApplyAccent(string? hex)
    {
        var color = TryParseColor(hex, out var parsed) ? parsed : ParseColor(DefaultAccentHex);
        Accent = color;
        AccentHex = ToHex(color);
        CategoryBrushes.Clear();

        var app = System.Windows.Application.Current;
        if (app != null)
        {
            var onAccent = GetReadableForeground(color);
            var res = app.Resources;

            res["LkAccentColor"] = color;
            res["LkAccentBrush"] = CreateFrozenBrush(color);
            res["LkAccentSoftBrush"] = CreateFrozenBrush(Color.FromArgb(0x24, color.R, color.G, color.B));
            res["LkAccentBorderBrush"] = CreateFrozenBrush(Color.FromArgb(0x80, color.R, color.G, color.B));
            res["LkOnAccentBrush"] = CreateFrozenBrush(onAccent);

            // Controles da WPF-UI (botões Primary, toggles, radios, barras de progresso) usam o accent do sistema.
            // Passamos a mesma cor nos quatro níveis para não surgirem variações de tom.
            ApplicationAccentColorManager.Apply(color, color, color, color);

            // Os pincéis específicos dos controles da WPF-UI são montados uma única vez a partir do accent
            // e não são recriados pelo Apply: sobrescrevemos aqui para a troca valer em tempo real.
            OverrideWpfUiAccentResources(res, color, onAccent);
        }

        AccentChanged?.Invoke();
    }

    private static void OverrideWpfUiAccentResources(ResourceDictionary res, Color accent, Color onAccent)
    {
        Color A(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);
        var hover = A(accent, 0xE6);
        var pressed = A(accent, 0xCC);

        void Set(string key, Color c)
        {
            res[key] = c;
            res[key + "Brush"] = CreateFrozenBrush(c);
        }
        void SetBrush(string key, Color c) => res[key] = CreateFrozenBrush(c);

        // Cores-base do accent (Color + Brush)
        Set("SystemAccentColor", accent);
        Set("SystemAccentColorPrimary", accent);
        Set("SystemAccentColorSecondary", accent);
        Set("SystemAccentColorTertiary", accent);
        Set("AccentFillColorDefault", accent);
        Set("AccentFillColorSecondary", hover);
        Set("AccentFillColorTertiary", pressed);
        SetBrush("AccentTextFillColorPrimaryBrush", accent);
        SetBrush("AccentTextFillColorSecondaryBrush", accent);
        SetBrush("AccentTextFillColorTertiaryBrush", pressed);
        SetBrush("AccentFillColorSelectedTextBackgroundBrush", A(accent, 0x66));

        // Texto e traços sobre o destaque: preto em destaques claros (ex.: branco), branco nos demais
        Set("TextOnAccentFillColorPrimary", onAccent);
        Set("TextOnAccentFillColorSecondary", A(onAccent, 0xB3));
        Set("TextOnAccentFillColorSelectedText", onAccent);

        // Botão Primary
        SetBrush("AccentButtonBackground", accent);
        SetBrush("AccentButtonBackgroundPointerOver", hover);
        SetBrush("AccentButtonBackgroundPressed", pressed);
        SetBrush("AccentButtonBorderBrushPressed", pressed);
        SetBrush("AccentButtonForeground", onAccent);
        SetBrush("AccentButtonForegroundPointerOver", onAccent);
        SetBrush("AccentButtonForegroundPressed", A(onAccent, 0xCC));
        SetBrush("AccentControlElevationBorderBrush", A(accent, 0x80));

        // ToggleSwitch, CheckBox, RadioButton
        SetBrush("ToggleSwitchFillOn", accent);
        SetBrush("ToggleSwitchFillOnPointerOver", hover);
        SetBrush("ToggleSwitchFillOnPressed", pressed);
        SetBrush("ToggleSwitchKnobFillOn", onAccent);
        SetBrush("ToggleSwitchKnobFillOnPointerOver", onAccent);
        SetBrush("ToggleSwitchKnobFillOnPressed", onAccent);
        SetBrush("CheckBoxCheckBackgroundFillChecked", accent);
        SetBrush("CheckBoxCheckBackgroundFillCheckedPointerOver", hover);
        SetBrush("CheckBoxCheckBackgroundFillCheckedPressed", pressed);
        SetBrush("RadioButtonOuterEllipseCheckedStroke", accent);
        SetBrush("RadioButtonOuterEllipseCheckedStrokePointerOver", hover);
    }

    /// <summary>Tom do destaque que representa uma categoria de arquivo (escala monocromática).</summary>
    public static SolidColorBrush GetCategoryBrush(FileCategory category)
    {
        if (CategoryBrushes.TryGetValue(category, out var cached))
            return cached;

        double t = CategoryIntensity.TryGetValue(category, out var v) ? v : 0.22;
        var brush = CreateFrozenBrush(Mix(ShadeBase, Accent, t));
        CategoryBrushes[category] = brush;
        return brush;
    }

    /// <summary>
    /// Cores reais por categoria: a exceção ao tema monocromático, usada só onde a cor carrega
    /// informação (gráfico de anéis e lista do Explorador). Tons médios e pouco saturados, na
    /// família das cores do ícone (verde-água, rosa, azul), legíveis sobre o fundo escuro.
    /// </summary>
    private static readonly Dictionary<FileCategory, SolidColorBrush> CategoryColorBrushes = new()
    {
        [FileCategory.Other] = CreateFrozenBrush(ParseColor("#8A8F98")),               // cinza
        [FileCategory.System] = CreateFrozenBrush(ParseColor("#7A9AEB")),              // azul
        [FileCategory.AppsAndGames] = CreateFrozenBrush(ParseColor("#A78BFA")),        // violeta
        [FileCategory.Videos] = CreateFrozenBrush(ParseColor("#D15E9C")),              // rosa
        [FileCategory.Documents] = CreateFrozenBrush(ParseColor("#32A893")),           // verde-água
        [FileCategory.DevAndCaches] = CreateFrozenBrush(ParseColor("#E0A458")),        // âmbar
        [FileCategory.InstallersAndImages] = CreateFrozenBrush(ParseColor("#5BB5D6")), // ciano
        [FileCategory.BackupsAndVms] = CreateFrozenBrush(ParseColor("#C9785A")),       // terracota
        [FileCategory.PhotosAndImages] = CreateFrozenBrush(ParseColor("#8CC265")),     // verde
        [FileCategory.Audio] = CreateFrozenBrush(ParseColor("#E07A7A")),               // coral
    };

    /// <summary>Cor real da categoria (independe da cor de destaque). Ver <see cref="CategoryColorBrushes"/>.</summary>
    public static SolidColorBrush GetCategoryColorBrush(FileCategory category) =>
        CategoryColorBrushes.TryGetValue(category, out var b) ? b : CategoryColorBrushes[FileCategory.Other];

    public sealed record CategoryLegendItem(string Name, SolidColorBrush Brush);

    /// <summary>Legenda do gráfico de anéis: nome de cada categoria com a sua cor.</summary>
    public static IReadOnlyList<CategoryLegendItem> CategoryLegend { get; } =
        Enum.GetValues<FileCategory>()
            .Select(c => new CategoryLegendItem(CategoryClassifier.GetMetadata(c).DisplayName, GetCategoryColorBrush(c)))
            .ToList();

    public static SolidColorBrush AccentBrush => CreateFrozenBrush(Accent);

    /// <summary>Preto ou branco, o que tiver mais contraste sobre <paramref name="background"/>.</summary>
    public static Color GetReadableForeground(Color background) =>
        RelativeLuminance(background) > 0.45 ? Color.FromRgb(0x0C, 0x0C, 0x0C) : Colors.White;

    public static Color Mix(Color from, Color to, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromRgb(
            (byte)Math.Round(from.R + (to.R - from.R) * t),
            (byte)Math.Round(from.G + (to.G - from.G) * t),
            (byte)Math.Round(from.B + (to.B - from.B) * t));
    }

    public static double RelativeLuminance(Color c)
    {
        static double Channel(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    public static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public static Color ParseColor(string hex) =>
        TryParseColor(hex, out var c) ? c : Colors.White;

    public static bool TryParseColor(string? hex, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var s = hex.Trim().TrimStart('#');
        if (s.Length != 6 || !uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            return false;
        color = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        return true;
    }

    public static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
}
