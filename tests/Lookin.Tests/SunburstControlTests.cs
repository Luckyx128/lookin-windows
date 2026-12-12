using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Lookin.App.Controls;
using Lookin.Core.Models;
using Xunit;

namespace Lookin.Tests;

public class SunburstControlTests
{
    /// <summary>Árvore determinística: raiz → 6 pastas → subpastas → arquivos, com tamanhos variados.</summary>
    internal static ScanResult BuildSampleScan()
    {
        var nodes = new List<ScanNode>();
        var lastChild = new Dictionary<int, int>();
        var rng = new Random(42);
        var categories = (FileCategory[])Enum.GetValues(typeof(FileCategory));

        int Add(string name, int parent, bool dir, long size, FileCategory cat)
        {
            int idx = nodes.Count;
            nodes.Add(new ScanNode
            {
                Name = name, ParentIndex = parent, FirstChildIndex = -1, NextSiblingIndex = -1,
                Flags = dir ? ScanNodeFlags.IsDirectory : ScanNodeFlags.None,
                SizeOnDisk = size, LogicalSize = size, Category = cat,
            });
            if (parent >= 0)
            {
                if (lastChild.TryGetValue(parent, out int prev))
                {
                    var p = nodes[prev]; p.NextSiblingIndex = idx; nodes[prev] = p;
                }
                else
                {
                    var p = nodes[parent]; p.FirstChildIndex = idx; nodes[parent] = p;
                }
                lastChild[parent] = idx;
            }
            return idx;
        }

        long Fill(int dir, int depth)
        {
            long total = 0;
            int count = depth < 3 ? rng.Next(3, 7) : rng.Next(2, 5);
            for (int i = 0; i < count; i++)
            {
                var cat = categories[rng.Next(categories.Length)];
                if (depth < 3 && rng.NextDouble() < 0.7)
                {
                    int sub = Add($"Pasta {depth}.{i}", dir, true, 0, cat);
                    long s = Fill(sub, depth + 1);
                    var n = nodes[sub]; n.SizeOnDisk = n.LogicalSize = s; nodes[sub] = n;
                    total += s;
                }
                else
                {
                    long s = (long)(Math.Pow(rng.NextDouble(), 2) * 8_000_000_000) + 1_000_000;
                    Add($"arquivo{depth}_{i}.bin", dir, false, s, cat);
                    total += s;
                }
            }
            return total;
        }

        int root = Add(@"C:\", -1, true, 0, FileCategory.System);
        long rootSize = Fill(root, 0);
        var r = nodes[root]; r.SizeOnDisk = r.LogicalSize = rootSize; nodes[root] = r;

        return new ScanResult
        {
            RootPath = @"C:\",
            Drive = new DriveOverview("C:", @"C:\", "System", "NTFS", DriveType.Fixed,
                1_000_000_000_000, 200_000_000_000, 800_000_000_000, true, true),
            ModeUsed = ScanMode.Win32Fast,
            ScannedAt = DateTimeOffset.UtcNow,
            Duration = TimeSpan.FromSeconds(1),
            AccountedOnDiskBytes = rootSize,
            AccountedLogicalBytes = rootSize,
            CloudPlaceholderBytes = 0,
            HardlinkSavedBytes = 0,
            ProtectedGapBytes = 0,
            Nodes = nodes.ToArray(),
        };
    }

    [Fact]
    public void Sunburst_WithNestedFolders_RendersRingsAroundCenter()
    {
        WpfStaTestRunner.Run(() =>
        {
            var chart = new SunburstControl { ScanResult = BuildSampleScan(), CurrentDirectoryIndex = 0 };
            WpfStaTestRunner.MeasureAndArrange(chart, 720, 600);
            chart.InvalidateVisualTree();

            var bmp = new RenderTargetBitmap(720, 600, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(chart);

            // Um ponto no primeiro anel (acima do centro) precisa estar pintado
            var px = new byte[4];
            bmp.CopyPixels(new System.Windows.Int32Rect(360, 300 - 110, 1, 1), px, 4, 0);
            Assert.True(px[3] > 0, "o primeiro anel não foi desenhado");

            // Inspeção visual opcional: LOOKIN_RENDER_DIR=<pasta> salva o PNG
            var dir = Environment.GetEnvironmentVariable("LOOKIN_RENDER_DIR");
            if (!string.IsNullOrEmpty(dir))
            {
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                using var fs = File.Create(Path.Combine(dir, "sunburst.png"));
                enc.Save(fs);
            }
        });
    }
}
