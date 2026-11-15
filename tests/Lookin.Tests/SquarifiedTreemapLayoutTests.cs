using System.Windows;
using Lookin.App.Controls;
using Xunit;

namespace Lookin.Tests;

public class SquarifiedTreemapLayoutTests
{
    private record TestItem(string Name, double Size);

    [Fact]
    public void ComputeLayout_WithEmptyOrZeroBounds_ReturnsEmpty()
    {
        var items = new List<TestItem>
        {
            new("Item1", 100),
            new("Item2", 200)
        };

        // Zero or negative width
        var res1 = SquarifiedTreemapLayout.ComputeLayout(items, x => x.Size, 0, 0, 0, 600);
        Assert.Empty(res1);

        // Zero or negative height
        var res2 = SquarifiedTreemapLayout.ComputeLayout(items, x => x.Size, 0, 0, 800, -10);
        Assert.Empty(res2);

        // Empty items list
        var res3 = SquarifiedTreemapLayout.ComputeLayout(Array.Empty<TestItem>(), x => x.Size, 0, 0, 800, 600);
        Assert.Empty(res3);

        // All items non-positive or NaN or Infinity
        var invalidItems = new List<TestItem>
        {
            new("Zero", 0),
            new("Negative", -50),
            new("NaN", double.NaN),
            new("Inf", double.PositiveInfinity)
        };
        var res4 = SquarifiedTreemapLayout.ComputeLayout(invalidItems, x => x.Size, 0, 0, 800, 600);
        Assert.Empty(res4);
    }

    [Fact]
    public void ComputeLayout_WithSingleItem_FillsEntireBounds()
    {
        var items = new List<TestItem> { new("SingleItem", 450.0) };
        double x = 10, y = 20, width = 800, height = 600;

        var layout = SquarifiedTreemapLayout.ComputeLayout(items, item => item.Size, x, y, width, height);

        Assert.Single(layout);
        var bounds = layout[0].Bounds;

        Assert.Equal(x, bounds.X, 4);
        Assert.Equal(y, bounds.Y, 4);
        Assert.Equal(width, bounds.Width, 4);
        Assert.Equal(height, bounds.Height, 4);
        Assert.Equal(width * height, bounds.Area, 2);
        Assert.Equal(450.0, layout[0].Value);
        Assert.Equal("SingleItem", layout[0].Item.Name);
    }

    [Fact]
    public void ComputeLayout_WithManyVariedItems_ExactAreaConservationZeroOverlapAndNoNaN()
    {
        // 50 varied items with wide range of values
        var random = new Random(42);
        var items = new List<TestItem>();
        for (int i = 0; i < 50; i++)
        {
            double val = Math.Pow(1.2, i) * 10 + random.Next(1, 100);
            items.Add(new TestItem($"Item_{i}", val));
        }

        double width = 1920.0;
        double height = 1080.0;
        double totalExpectedArea = width * height;

        var layout = SquarifiedTreemapLayout.ComputeLayout(items, item => item.Size, 0, 0, width, height);

        Assert.Equal(items.Count, layout.Count);

        double totalComputedArea = 0.0;

        for (int i = 0; i < layout.Count; i++)
        {
            var rect = layout[i].Bounds;

            // 1. Zero NaN or Negative
            Assert.False(double.IsNaN(rect.X), $"Item {i} X is NaN");
            Assert.False(double.IsNaN(rect.Y), $"Item {i} Y is NaN");
            Assert.False(double.IsNaN(rect.Width), $"Item {i} Width is NaN");
            Assert.False(double.IsNaN(rect.Height), $"Item {i} Height is NaN");

            Assert.False(double.IsInfinity(rect.X), $"Item {i} X is Infinity");
            Assert.False(double.IsInfinity(rect.Y), $"Item {i} Y is Infinity");
            Assert.False(double.IsInfinity(rect.Width), $"Item {i} Width is Infinity");
            Assert.False(double.IsInfinity(rect.Height), $"Item {i} Height is Infinity");

            Assert.True(rect.X >= -1e-5, $"Item {i} X ({rect.X}) is negative");
            Assert.True(rect.Y >= -1e-5, $"Item {i} Y ({rect.Y}) is negative");
            Assert.True(rect.Width > 0, $"Item {i} Width ({rect.Width}) must be positive");
            Assert.True(rect.Height > 0, $"Item {i} Height ({rect.Height}) must be positive");

            // 2. All within bounds
            Assert.True(rect.Right <= width + 1e-4, $"Item {i} Right ({rect.Right}) exceeds width ({width})");
            Assert.True(rect.Bottom <= height + 1e-4, $"Item {i} Bottom ({rect.Bottom}) exceeds height ({height})");

            totalComputedArea += rect.Area;
        }

        // 3. Exact Area Conservation
        double areaDiff = Math.Abs(totalComputedArea - totalExpectedArea);
        double relativeDiff = areaDiff / totalExpectedArea;
        Assert.True(relativeDiff < 0.001, $"Area conservation difference too high: {relativeDiff:P4} (computed {totalComputedArea}, expected {totalExpectedArea})");

        // 4. Zero Overlap Between Rectangles
        for (int i = 0; i < layout.Count; i++)
        {
            Rect rectA = layout[i].Rect;

            for (int j = i + 1; j < layout.Count; j++)
            {
                Rect rectB = layout[j].Rect;

                Rect intersection = Rect.Intersect(rectA, rectB);
                if (intersection != Rect.Empty)
                {
                    double overlapArea = intersection.Width * intersection.Height;
                    Assert.True(overlapArea < 1e-3,
                        $"Overlap detected between item {layout[i].Item.Name} and {layout[j].Item.Name}: Overlap area = {overlapArea} (W={intersection.Width}, H={intersection.Height})");
                }
            }
        }
    }
}
