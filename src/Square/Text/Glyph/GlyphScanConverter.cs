namespace Square.Text.Glyph;

internal static class GlyphScanConverter
{
    internal const int MaxDimension = 4096;

    internal static RasterizedGlyph EmptyMask(float advance) => CreateGlyph(0, 0, 0, 0, 0, advance, []);

    internal static RasterizedGlyph? Rasterize(List<GlyphOutline.Edge> edges, float advance)
    {
        if (edges.Count == 0) return EmptyMask(advance);

        var left = Math.Floor(edges.Min(edge => Math.Min(edge.Top.X, edge.Bottom.X)));
        var right = Math.Ceiling(edges.Max(edge => Math.Max(edge.Top.X, edge.Bottom.X)));
        edges.Sort(static (a, b) => a.Top.Y.CompareTo(b.Top.Y));
        var top = Math.Floor(edges[0].Top.Y);
        var bottom = Math.Ceiling(edges.Max(edge => edge.Bottom.Y));
        if (!double.IsFinite(left + right + top + bottom) ||
            left < int.MinValue || right > int.MaxValue || top < int.MinValue || bottom > int.MaxValue ||
            right - left > MaxDimension || bottom - top > MaxDimension) return null;

        var width = (int)(right - left);
        var height = (int)(bottom - top);
        var stride = (width + 3) & ~3;
        var coverage = new byte[stride * height];
        var row = new double[width];
        var active = new List<GlyphOutline.Edge>();
        var cuts = new List<double>();
        var crossings = new List<Crossing>();
        var next = 0;

        // SkScan_AAAPath.cpp:34–88. Split at pixel rows, vertices and edge intersections,
        // then integrate the trapezoids of the nonzero winding intervals.
        for (var y = 0; y < height; y++)
        {
            var start = top + y;
            var end = start + 1;
            active.RemoveAll(edge => edge.Bottom.Y <= start);
            while (next < edges.Count && edges[next].Top.Y < end)
                active.Add(edges[next++]);
            if (active.Count == 0) continue;

            cuts.Clear();
            cuts.Add(start);
            cuts.Add(end);
            for (var i = 0; i < active.Count; i++)
            {
                var edge = active[i];
                if (edge.Top.Y > start) cuts.Add(edge.Top.Y);
                if (edge.Bottom.Y < end) cuts.Add(edge.Bottom.Y);
                for (var j = 0; j < i; j++)
                    AddIntersection(edge, active[j], start, end, cuts);
            }
            cuts.Sort();

            for (var i = 1; i < cuts.Count; i++)
            {
                var bandTop = cuts[i - 1];
                var bandBottom = cuts[i];
                if (bandBottom <= bandTop) continue;
                var middle = (bandTop + bandBottom) * 0.5;
                crossings.Clear();
                foreach (var edge in active)
                    if (edge.Top.Y <= middle && middle < edge.Bottom.Y)
                        crossings.Add(new Crossing(edge.XAt(bandTop) - left, edge.XAt(bandBottom) - left, edge.Winding));
                crossings.Sort(static (a, b) => (a.Top + a.Bottom).CompareTo(b.Top + b.Bottom));

                var winding = 0;
                Crossing enter = default;
                foreach (var cross in crossings)
                {
                    if (winding == 0) enter = cross;
                    winding += cross.Winding;
                    if (winding == 0) AddTrapezoid(row, enter, cross, bandBottom - bandTop);
                }
            }

            for (var x = 0; x < width; x++)
                coverage[y * stride + x] = (byte)(Math.Clamp(row[x], 0, 1) * 255 + 0.5);
            Array.Clear(row);
        }

        return CreateGlyph(width, height, stride, (int)left, (int)top, advance, coverage);
    }

    private static void AddIntersection(GlyphOutline.Edge a, GlyphOutline.Edge b, double start, double end, List<double> cuts)
    {
        var top = Math.Max(start, Math.Max(a.Top.Y, b.Top.Y));
        var bottom = Math.Min(end, Math.Min(a.Bottom.Y, b.Bottom.Y));
        if (bottom <= top) return;
        var topDelta = a.XAt(top) - b.XAt(top);
        var bottomDelta = a.XAt(bottom) - b.XAt(bottom);
        if ((topDelta < 0 && bottomDelta > 0) || (topDelta > 0 && bottomDelta < 0))
            cuts.Add(top + (bottom - top) * topDelta / (topDelta - bottomDelta));
    }

    private static void AddTrapezoid(double[] row, Crossing a, Crossing b, double height)
    {
        var first = Math.Max(0, (int)Math.Floor(Math.Min(a.Top, a.Bottom)));
        var last = Math.Min(row.Length, (int)Math.Ceiling(Math.Max(b.Top, b.Bottom)));
        for (var x = first; x < last; x++)
            row[x] += height * (AreaUnderEdge(b.Top - x, b.Bottom - x) - AreaUnderEdge(a.Top - x, a.Bottom - x));
    }

    // Integrate clamp(x, 0, 1) along a linear edge, normalized to a strip of height one.
    private static double AreaUnderEdge(double a, double b)
    {
        var low = Math.Min(a, b);
        var high = Math.Max(a, b);
        if (high <= 0) return 0;
        if (low >= 1) return 1;
        if (low >= 0 && high <= 1) return (low + high) * 0.5;
        var insideStart = Math.Max(0, low);
        var insideEnd = Math.Min(1, high);
        var ramp = (insideEnd - insideStart) * (insideEnd + insideStart) * 0.5;
        return (ramp + Math.Max(0, high - 1)) / (high - low);
    }

    private static RasterizedGlyph CreateGlyph(int width, int height, int stride, int left, int top, float advance, byte[] coverage) => new()
    {
        Width = width, Height = height, Stride = stride, OffsetX = left, OffsetY = top, AdvanceX = advance, Coverage = coverage
    };

    private readonly record struct Crossing(double Top, double Bottom, int Winding);
}
