using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Lookin.Core.Models;
using Lookin.Monitor.Contracts;

namespace Lookin.App.Converters;

public class BytesToStringConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is long l) return ByteFormatter.Format(l);
        if (value is int i) return ByteFormatter.Format(i);
        if (value is double d) return ByteFormatter.Format((long)d);
        return "0 B";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw fresh();
    private static NotImplementedException fresh() => new();
}

public class PercentageToStringConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is double d) return $"{d:N1}%";
        if (value is float f) return $"{f:N1}%";
        return "0%";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotImplementedException();
}

public class CategoryToColorConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        // Tema monocromático: cada categoria é um tom da cor de destaque
        if (value is FileCategory cat)
            return Lookin.App.Services.ThemeService.GetCategoryBrush(cat);
        return Lookin.App.Services.ThemeService.GetCategoryBrush(FileCategory.Other);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotImplementedException();
}

/// <summary>Cor real da categoria (não monocromática), para casar a lista com o gráfico de anéis.</summary>
public class CategoryToVividColorConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Lookin.App.Services.ThemeService.GetCategoryColorBrush(value is FileCategory cat ? cat : FileCategory.Other);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotImplementedException();
}

public class AlertSeverityToColorConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        // Tema monocromático: alertas usam o destaque; informativos ficam em cinza neutro.
        // A gravidade continua distinguível pelo ícone (Dismiss / Warning / Info).
        return value is AlertSeverity.Critical or AlertSeverity.Warning
            ? Lookin.App.Services.ThemeService.AccentBrush
            : Lookin.App.Services.ThemeService.CreateFrozenBrush(Color.FromRgb(0x73, 0x73, 0x73));
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotImplementedException();
}

public class AlertSeverityToIconConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is AlertSeverity sev)
        {
            return sev switch
            {
                AlertSeverity.Critical => Wpf.Ui.Controls.SymbolRegular.DismissCircle24,
                AlertSeverity.Warning => Wpf.Ui.Controls.SymbolRegular.Warning24,
                _ => Wpf.Ui.Controls.SymbolRegular.Info24
            };
        }
        return Wpf.Ui.Controls.SymbolRegular.Info24;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotImplementedException();
}

/// <summary>True quando todos os valores têm a mesma representação textual (ex.: aba ativa == CommandParameter).</summary>
public class EqualsMultiConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Length < 2) return false;
        var first = values[0]?.ToString();
        return values.Skip(1).All(v => string.Equals(first, v?.ToString(), StringComparison.Ordinal));
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture) => throw new NotImplementedException();
}

public class InverseBooleanConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is bool b ? !b : false;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is bool b ? !b : false;
    }
}

public class FlexibleVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool isVisible = false;

        switch (value)
        {
            case bool b:
                isVisible = b;
                break;
            case int i:
                isVisible = i > 0;
                break;
            case long l:
                isVisible = l > 0;
                break;
            case double d:
                isVisible = d > 0;
                break;
            case string s:
                isVisible = !string.IsNullOrWhiteSpace(s);
                break;
            case System.Collections.ICollection col:
                isVisible = col.Count > 0;
                break;
            case System.Collections.IEnumerable enumerable:
                var enumerator = enumerable.GetEnumerator();
                isVisible = enumerator.MoveNext();
                break;
            case not null:
                isVisible = true;
                break;
            default:
                isVisible = false;
                break;
        }

        bool invert = string.Equals(parameter as string, "Inverse", StringComparison.OrdinalIgnoreCase);
        if (invert)
            isVisible = !isVisible;

        return isVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotImplementedException();
}
