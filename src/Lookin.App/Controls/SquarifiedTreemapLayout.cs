using System.Windows;

namespace Lookin.App.Controls;

public readonly record struct TreemapRectangle(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public double Area => Width * Height;
    public double AspectRatio => Height > 0 && Width > 0 ? Math.Max(Width / Height, Height / Width) : 1.0;

    public Rect ToRect() => new(X, Y, Math.Max(0, Width), Math.Max(0, Height));
}

public sealed record TreemapLayoutItem<T>(T Item, double Value, TreemapRectangle Bounds)
{
    public Rect Rect => Bounds.ToRect();
}

/// <summary>
/// Implementação pura e determinística do algoritmo Squarified Treemap (Bruls, Huizing, van Wijk).
/// Não possui dependência de dispatcher e é 100% testável unitariamente.
/// </summary>
public static class SquarifiedTreemapLayout
{
    public static List<TreemapLayoutItem<T>> ComputeLayout<T>(
        IReadOnlyList<T> items,
        Func<T, double> valueSelector,
        Rect bounds)
    {
        return ComputeLayout(items, valueSelector, bounds.X, bounds.Y, bounds.Width, bounds.Height);
    }

    public static List<TreemapLayoutItem<T>> ComputeLayout<T>(
        IReadOnlyList<T> items,
        Func<T, double> valueSelector,
        double x,
        double y,
        double width,
        double height)
    {
        var result = new List<TreemapLayoutItem<T>>(items?.Count ?? 0);
        if (items == null || items.Count == 0 || width <= 0 || height <= 0)
            return result;

        // 1. Extrair e ordenar itens de forma descendente por valor
        var entries = new List<(T Item, double Value)>(items.Count);
        double totalValue = 0.0;

        foreach (var item in items)
        {
            double val = valueSelector(item);
            if (val > 0 && !double.IsNaN(val) && !double.IsInfinity(val))
            {
                entries.Add((item, val));
                totalValue += val;
            }
        }

        if (entries.Count == 0 || totalValue <= 0.0)
            return result;

        entries.Sort((a, b) => b.Value.CompareTo(a.Value));

        // 2. Normalizar valores para a área total disponível
        double totalArea = width * height;
        double scale = totalArea / totalValue;

        var normalizedAreas = new double[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            normalizedAreas[i] = entries[i].Value * scale;
        }

        // 3. Executar o algoritmo squarified
        double curX = x;
        double curY = y;
        double curW = width;
        double curH = height;

        int rowStart = 0;
        int rowLength = 0;
        double rowArea = 0.0;

        for (int i = 0; i < entries.Count; i++)
        {
            double itemArea = normalizedAreas[i];
            double side = Math.Min(curW, curH);

            if (rowLength == 0)
            {
                rowStart = i;
                rowLength = 1;
                rowArea = itemArea;
            }
            else
            {
                double currentWorst = WorstAspectRatio(rowArea, normalizedAreas, rowStart, rowLength, side);
                double candidateWorst = WorstAspectRatio(rowArea + itemArea, normalizedAreas, rowStart, rowLength + 1, side);

                if (candidateWorst <= currentWorst)
                {
                    rowLength++;
                    rowArea += itemArea;
                }
                else
                {
                    // Fixar a linha atual e posicionar
                    LayoutRow(entries, normalizedAreas, rowStart, rowLength, rowArea, ref curX, ref curY, ref curW, ref curH, result);

                    // Iniciar nova linha
                    rowStart = i;
                    rowLength = 1;
                    rowArea = itemArea;
                }
            }
        }

        if (rowLength > 0)
        {
            LayoutRow(entries, normalizedAreas, rowStart, rowLength, rowArea, ref curX, ref curY, ref curW, ref curH, result);
        }

        return result;
    }

    private static double WorstAspectRatio(
        double rowArea,
        double[] areas,
        int start,
        int length,
        double side)
    {
        if (side <= 0 || rowArea <= 0)
            return double.MaxValue;

        double s2 = side * side;
        double rowArea2 = rowArea * rowArea;
        double maxAspect = 0.0;

        for (int i = start; i < start + length; i++)
        {
            double a = areas[i];
            if (a <= 0) continue;

            // Aspect ratio é max(w/h, h/w). Com rowWidth = rowArea / side:
            // itemLen = a / rowWidth = a * side / rowArea
            // r1 = (rowArea / side) / (a * side / rowArea) = rowArea^2 / (s^2 * a)
            // r2 = (a * side / rowArea) / (rowArea / side) = (s^2 * a) / rowArea^2
            double r1 = rowArea2 / (s2 * a);
            double r2 = (s2 * a) / rowArea2;
            double aspect = Math.Max(r1, r2);

            if (aspect > maxAspect)
                maxAspect = aspect;
        }

        return maxAspect;
    }

    private static void LayoutRow<T>(
        List<(T Item, double Value)> entries,
        double[] areas,
        int start,
        int length,
        double rowArea,
        ref double curX,
        ref double curY,
        ref double curW,
        ref double curH,
        List<TreemapLayoutItem<T>> result)
    {
        if (curW <= 0 || curH <= 0 || length <= 0)
            return;

        bool isHorizontalSplit = curW < curH; // Se altura for maior, divide horizontalmente (row ocupa faixa horizontal)

        if (isHorizontalSplit)
        {
            // A faixa ocupa toda a largura curW e tem altura rowHeight
            double rowHeight = rowArea / curW;
            double itemX = curX;

            for (int i = start; i < start + length; i++)
            {
                double a = areas[i];
                double itemWidth = rowHeight > 0 ? a / rowHeight : 0;

                // Ajuste de borda no último item para evitar frestas de arredondamento
                if (i == start + length - 1)
                {
                    itemWidth = Math.Max(0, (curX + curW) - itemX);
                }

                var rect = new TreemapRectangle(itemX, curY, itemWidth, rowHeight);
                result.Add(new TreemapLayoutItem<T>(entries[i].Item, entries[i].Value, rect));
                itemX += itemWidth;
            }

            curY += rowHeight;
            curH = Math.Max(0, curH - rowHeight);
        }
        else
        {
            // A faixa ocupa toda a altura curH e tem largura rowWidth
            double rowWidth = rowArea / curH;
            double itemY = curY;

            for (int i = start; i < start + length; i++)
            {
                double a = areas[i];
                double itemHeight = rowWidth > 0 ? a / rowWidth : 0;

                // Ajuste de borda no último item para evitar frestas de arredondamento
                if (i == start + length - 1)
                {
                    itemHeight = Math.Max(0, (curY + curH) - itemY);
                }

                var rect = new TreemapRectangle(curX, itemY, rowWidth, itemHeight);
                result.Add(new TreemapLayoutItem<T>(entries[i].Item, entries[i].Value, rect));
                itemY += itemHeight;
            }

            curX += rowWidth;
            curW = Math.Max(0, curW - rowWidth);
        }
    }
}
