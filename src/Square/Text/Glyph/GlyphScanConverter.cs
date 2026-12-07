using System.Buffers;
using Square.Graphics;

namespace Square.Text.Glyph;

internal static class GlyphScanConverter
{
    internal const int MaxDimension = 4096;

    internal static RasterizedGlyph EmptyMask(float advance) => CreateGlyph(0, 0, 0, 0, 0, advance, []);

    internal static Rect? GetPixelBounds(List<GlyphOutline.Edge> edges)
    {
        if (edges.Count == 0) return Rect.Empty;

        var minX = float.PositiveInfinity;
        var maxX = float.NegativeInfinity;
        var minY = float.PositiveInfinity;
        var maxY = float.NegativeInfinity;
        foreach (var edge in edges)
        {
            minX = Math.Min(minX, Math.Min(edge.Top.X, edge.Bottom.X));
            maxX = Math.Max(maxX, Math.Max(edge.Top.X, edge.Bottom.X));
            minY = Math.Min(minY, edge.Top.Y);
            maxY = Math.Max(maxY, edge.Bottom.Y);
        }
        var left = Math.Floor(minX);
        var right = Math.Ceiling(maxX);
        var top = Math.Floor(minY);
        var bottom = Math.Ceiling(maxY);
        if (!double.IsFinite(left + right + top + bottom) ||
            left < int.MinValue || right > int.MaxValue || top < int.MinValue || bottom > int.MaxValue ||
            right - left > MaxDimension || bottom - top > MaxDimension) return null;

        return new Rect((int)left, (int)top, (int)(right - left), (int)(bottom - top));
    }

    internal static RasterizedGlyph? Rasterize(List<GlyphOutline.Edge> edges, float advance, bool symmetricSmoothing = true)
    {
        if (edges.Count == 0) return EmptyMask(advance);
        if (GetPixelBounds(edges) is not { } bounds) return null;
        var left = (int)bounds.X;
        var top = (int)bounds.Y;
        var width = (int)bounds.Width;
        var height = (int)bounds.Height;
        edges.Sort(static (a, b) => a.Top.Y.CompareTo(b.Top.Y));
        var stride = (width + 3) & ~3;
        var coverage = new byte[stride * height];
        Crossing[]? rented = null;
        Span<Crossing> active = edges.Count <= 96 ? stackalloc Crossing[edges.Count]
            : (rented = ArrayPool<Crossing>.Shared.Rent(edges.Count));
        Span<double> row = width <= 256 ? stackalloc double[width] : new double[width];
        try
        {
            ScanRows(edges, active, row, left, top, height, stride, coverage, symmetricSmoothing);
        }
        finally { if (rented != null) ArrayPool<Crossing>.Shared.Return(rented); }
        return CreateGlyph(width, height, stride, left, top, advance, coverage);
    }

    private static void ScanRows(List<GlyphOutline.Edge> edges, Span<Crossing> active, Span<double> row,
        double left, double top, int height, int stride, byte[] coverage, bool symmetricSmoothing)
    {
        var next = 0;
        var count = 0;
        List<double>? intersections = null;
        for (var y = 0; y < height; y++)
        {
            row.Clear();
            var start = top + y;
            var rowEnd = start + 1;
            while (start < rowEnd)
            {
                // Sweep to the next vertex or row boundary. All active edges span the entire band.
                var end = rowEnd;
                var live = 0;
                for (var i = 0; i < count; i++)
                {
                    var crossing = active[i];
                    if (crossing.Edge.Bottom.Y <= start) continue;
                    active[live++] = crossing;
                    end = Math.Min(end, crossing.Edge.Bottom.Y);
                }
                while (next < edges.Count && edges[next].Top.Y <= start)
                {
                    var edge = edges[next++];
                    active[live++].Edge = edge;
                    end = Math.Min(end, edge.Bottom.Y);
                }
                count = live;
                if (next < edges.Count) end = Math.Min(end, edges[next].Top.Y);
                var band = active[..count];
                if (!symmetricSmoothing)
                {
                    // Natural (asymmetric) smoothing samples one scanline in Y and preserves horizontal coverage.
                    var center = rowEnd - 0.5;
                    if (start <= center && center < end)
                    {
                        SortCrossings(band, center, center, left);
                        FillBand(band, row, 1);
                    }
                    start = end;
                    continue;
                }
                SortCrossings(band, start, end, left);
                // SkScan_AAAPath.cpp:34–88. Integrate nonzero winding spans. Straight edges
                // ordered the same way at both ends of a vertex-free band cannot cross inside it.
                if (ChangesOrder(band)) FillIntersectingBand(band, row, left, start, end, rowEnd, ref intersections);
                else FillBand(band, row, end - start);
                start = end;
            }
            for (var x = 0; x < row.Length; x++)
                coverage[y * stride + x] = (byte)(Math.Clamp(row[x], 0, 1) * 255 + 0.5);
        }
    }

    private static void SortCrossings(Span<Crossing> band, double start, double end, double left)
    {
        for (var i = 0; i < band.Length; i++)
        {
            ref var crossing = ref band[i];
            crossing.Top = crossing.Edge.XAt(start) - left;
            crossing.Bottom = crossing.Edge.XAt(end) - left;
        }
        // Adjacent bands usually retain their left-to-right order. Limit insertion sort to short lists.
        if (band.Length > 32)
        {
            band.Sort(static (a, b) => a.SortKey.CompareTo(b.SortKey));
            return;
        }
        for (var i = 1; i < band.Length; i++)
        {
            var crossing = band[i];
            var j = i;
            while (j > 0 && band[j - 1].SortKey > crossing.SortKey)
            {
                band[j] = band[j - 1];
                j--;
            }
            band[j] = crossing;
        }
    }

    private static bool ChangesOrder(ReadOnlySpan<Crossing> band)
    {
        for (var i = 1; i < band.Length; i++)
            if (band[i - 1].Top > band[i].Top || band[i - 1].Bottom > band[i].Bottom) return true;
        return false;
    }

    private static void FillIntersectingBand(Span<Crossing> band, Span<double> row, double left, double start,
        double end, double rowEnd, ref List<double>? intersections)
    {
        var cuts = intersections ??= [];
        cuts.Clear();
        // Use the pair's full overlap in this pixel row: an unrelated vertex must not change
        // the rounding of the intersection ordinate or the final 8-bit coverage.
        for (var i = 1; i < band.Length; i++)
        {
            for (var j = 0; j < i; j++)
            {
                var cut = IntersectionY(band[i].Edge, band[j].Edge, rowEnd - 1, rowEnd);
                if (cut > start && cut < end) cuts.Add(cut);
            }
        }
        cuts.Sort();
        cuts.Add(end);
        foreach (var cut in cuts)
        {
            if (cut <= start) continue;
            SortCrossings(band, start, cut, left);
            FillBand(band, row, cut - start);
            start = cut;
        }
    }

    private static void FillBand(ReadOnlySpan<Crossing> band, Span<double> row, double height)
    {
        var winding = 0;
        Crossing enter = default;
        foreach (ref readonly var cross in band)
        {
            if (winding == 0) enter = cross;
            winding += cross.Edge.Winding;
            if (winding == 0) AddTrapezoid(row, enter, cross, height);
        }
    }

    private static double IntersectionY(GlyphOutline.Edge a, GlyphOutline.Edge b, double start, double end)
    {
        var top = Math.Max(start, Math.Max(a.Top.Y, b.Top.Y));
        var bottom = Math.Min(end, Math.Min(a.Bottom.Y, b.Bottom.Y));
        if (bottom <= top) return double.NaN;
        var topDelta = a.XAt(top) - b.XAt(top);
        var bottomDelta = a.XAt(bottom) - b.XAt(bottom);
        if ((topDelta < 0 && bottomDelta > 0) || (topDelta > 0 && bottomDelta < 0))
            return top + (bottom - top) * topDelta / (topDelta - bottomDelta);
        return double.NaN;
    }

    private static void AddTrapezoid(Span<double> row, in Crossing a, in Crossing b, double height)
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

    private struct Crossing
    {
        internal GlyphOutline.Edge Edge;
        internal double Top;
        internal double Bottom;
        internal readonly double SortKey => Top + Bottom;
    }
}
