using System.Buffers;
using Square.Graphics;

namespace Square.Text.Glyph;

internal static class GlyphScanConverter
{
    internal const int MaxDimension = 4096;

    internal static RasterizedGlyph EmptyMask(float advance) => CreateGlyph(0, 0, 0, 0, 0, advance, []);

    internal static RasterizedGlyph? RasterizeMonochrome(List<GlyphOutline.Edge> edges,
        List<GlyphOutline.Edge> verticalEdges, float advance)
    {
        if (GetPixelBounds(edges) is not { } bounds) return null;
        if (bounds.IsEmpty) return EmptyMask(advance);
        var width = (int)bounds.Width;
        var height = (int)bounds.Height;
        var stride = (width + 3) & ~3;
        var mask = new byte[height * stride];
        var buffer = ArrayPool<Crossing>.Shared.Rent(Math.Max(edges.Count, verticalEdges.Count));
        try
        {
            Sweep(edges, bounds.Top, bounds.Left, height, width, stride, 1, fill: true);
            Sweep(edges, bounds.Top, bounds.Left, height, width, stride, 1, fill: false);
            Sweep(verticalEdges, bounds.Left, bounds.Top, width, height, 1, stride, fill: false);
        }
        finally { ArrayPool<Crossing>.Shared.Return(buffer); }
        return CreateGlyph(width, height, stride, (int)bounds.Left, (int)bounds.Top, advance, mask);

        void Sweep(List<GlyphOutline.Edge> source, double top, double left, int rows, int columns,
            int rowStep, int columnStep, bool fill)
        {
            for (var y = 0; y < rows; y++)
            {
                var center = top + y + 0.5;
                var count = 0;
                foreach (var edge in source)
                    if (edge.Top.Y <= center && center < edge.Bottom.Y) buffer[count++].Edge = edge;
                var crossings = buffer.AsSpan(0, count);
                SortCrossings(crossings, center, center, left);
                var winding = 0;
                var start = 0.0;
                foreach (ref readonly var crossing in crossings)
                {
                    if (winding == 0) start = crossing.Top;
                    winding += crossing.Edge.Winding;
                    if (winding != 0 || crossing.Top <= start) continue;
                    var first = (int)Math.Ceiling(start - 0.5);
                    var end = (int)Math.Ceiling(crossing.Top - 0.5);
                    var offset = y * rowStep;
                    if (fill)
                    {
                        mask.AsSpan(offset + first, end - first).Fill(255);
                    }
                    else if (first == end)
                    {
                        // A thin stroke fell between two sample centers. Recover just one pixel
                        // if neither neighbor already carries ink on this scanline.
                        if (first > 0 && mask[offset + (first - 1) * columnStep] != 0) continue;
                        if (first < columns && mask[offset + first * columnStep] != 0) continue;
                        var pixel = (int)Math.Floor((start + crossing.Top) * 0.5);
                        if ((uint)pixel < (uint)columns) mask[offset + pixel * columnStep] = 255;
                    }
                }
            }
        }
    }

    internal static Rect? GetPixelBounds(List<GlyphOutline.Edge> edges) => GetPixelBounds(edges, out _, out _);

    private static Rect? GetPixelBounds(List<GlyphOutline.Edge> edges, out float minX, out float maxX)
    {
        minX = float.PositiveInfinity;
        maxX = float.NegativeInfinity;
        if (edges.Count == 0) return Rect.Empty;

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

    internal static RasterizedGlyph? Rasterize(GlyphOutline outline, float advance) => outline.SymmetricSmoothing
        ? Rasterize(outline.Edges, advance) : Rasterize(outline.VerticalEdges!, advance, byColumn: true);

    internal static RasterizedGlyph? Rasterize(List<GlyphOutline.Edge> edges, float advance) => Rasterize(edges, advance, byColumn: false);

    private static RasterizedGlyph? Rasterize(List<GlyphOutline.Edge> edges, float advance, bool byColumn)
    {
        if (edges.Count == 0) return EmptyMask(advance);
        if (GetPixelBounds(edges, out var crossMin, out var crossMax) is not { } bounds) return null;
        var left = (int)bounds.X;
        var top = (int)bounds.Y;
        var width = (int)(byColumn ? bounds.Height : bounds.Width);
        var height = (int)(byColumn ? bounds.Width : bounds.Height);
        var crossSize = (int)bounds.Width;
        edges.Sort(static (a, b) => a.Top.Y.CompareTo(b.Top.Y));
        var stride = (width + 3) & ~3;
        var coverage = new byte[stride * height];
        Crossing[]? rented = null;
        Span<Crossing> active = edges.Count <= 96 ? stackalloc Crossing[edges.Count]
            : (rented = ArrayPool<Crossing>.Shared.Rent(edges.Count));
        Span<double> row = crossSize <= 256 ? stackalloc double[crossSize] : new double[crossSize];
        try
        {
            ScanRows(edges, active, row, left, top, (int)bounds.Height, stride, coverage,
                byColumn ? new NaturalCoverage((double)crossMin - left, (double)crossMax - left) : null);
        }
        finally { if (rented != null) ArrayPool<Crossing>.Shared.Return(rented); }
        return CreateGlyph(width, height, stride, byColumn ? top : left, byColumn ? left : top, advance, coverage);
    }

    private static void ScanRows(List<GlyphOutline.Edge> edges, Span<Crossing> active, Span<double> row,
        double left, double top, int height, int stride, byte[] coverage, NaturalCoverage? natural)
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
                SortCrossings(band, start, end, left);
                // SkScan_AAAPath.cpp:34–88. Integrate nonzero winding spans. Straight edges
                // ordered the same way at both ends of a vertex-free band cannot cross inside it.
                if (ChangesOrder(band)) FillIntersectingBand(band, row, left, start, end, rowEnd, ref intersections, natural);
                else FillBand(band, row, end - start, natural);
                start = end;
            }
            if (natural != null)
                for (var i = 1; i < row.Length; i++) row[i] += row[i - 1];
            for (var x = 0; x < row.Length; x++)
                coverage[natural == null ? y * stride + x : x * stride + y] = (byte)(Math.Clamp(row[x], 0, 1) * 255 + 0.5);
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
        double end, double rowEnd, ref List<double>? intersections, NaturalCoverage? natural)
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
            FillBand(band, row, cut - start, natural);
            start = cut;
        }
    }

    private static void FillBand(ReadOnlySpan<Crossing> band, Span<double> row, double height, NaturalCoverage? natural)
    {
        if (natural != null)
        {
            natural.AddBand(band, row, height);
            return;
        }
        var winding = 0;
        Crossing enter = default;
        foreach (ref readonly var cross in band)
        {
            if (winding == 0) enter = cross;
            winding += cross.Edge.Winding;
            if (winding == 0) AddTrapezoid(row, enter, cross, height);
        }
    }

    // Natural rendering uses whole rows in Y and continuous coverage in X. Sweep the transposed
    // outline, including horizontal edges. Between consecutive cuts every span covers the same
    // row centers. Its horizontal contribution is exactly the width of that slice.
    private sealed class NaturalCoverage(double minY, double maxY)
    {
        // Only rows whose centers are within the fitted outline are available to an edge dropout.
        private readonly int _firstRow = (int)Math.Ceiling(Math.Round(minY * 64) / 64 - 0.5);
        private readonly int _endRow = (int)Math.Floor(Math.Round(maxY * 64) / 64 + 0.5);
        private readonly List<double> _cuts = [];
        private readonly List<(int First, int End)> _hits = [];
        private readonly List<(int Gap, int Row, double Thickness)> _misses = [];

        internal void AddBand(ReadOnlySpan<Crossing> band, Span<double> column, double width)
        {
            if (band.IsEmpty) return;
            _cuts.Clear();
            foreach (ref readonly var edge in band)
            {
                var min = Math.Min(edge.Top, edge.Bottom);
                var max = Math.Max(edge.Top, edge.Bottom);
                // Row centers determine hits; row boundaries determine which row contains a dropout.
                for (var level = Math.Floor(min * 2) + 1; level < max * 2; level++)
                    _cuts.Add((level * 0.5 - edge.Top) / (edge.Bottom - edge.Top));
            }
            _cuts.Sort();
            _cuts.Add(1);
            var previous = 0.0;
            foreach (var cut in _cuts)
            {
                if (cut <= previous) continue;
                AddSlice(band, column, (previous + cut) * 0.5, (cut - previous) * width);
                previous = cut;
            }
        }

        private void AddSlice(ReadOnlySpan<Crossing> band, Span<double> column, double t, double width)
        {
            _hits.Clear();
            _misses.Clear();
            var winding = 0;
            var start = 0.0;
            for (var i = 0; i < band.Length; i++)
            {
                ref readonly var edge = ref band[i];
                var change = edge.Edge.Winding;
                // Two contours sharing an edge have no internal boundary in the filled outline.
                while (i + 1 < band.Length && edge.Top == band[i + 1].Top && edge.Bottom == band[i + 1].Bottom)
                    change += band[++i].Edge.Winding;
                var y = edge.Top + (edge.Bottom - edge.Top) * t;
                if (winding == 0) start = y;
                winding += change;
                if (winding != 0 || y <= start) continue;
                var first = (int)Math.Ceiling(start - 0.5);
                // OpenType scan conversion also lights a center lying exactly on the outline.
                var end = (int)Math.Floor(y + 0.5);
                if (first < end)
                {
                    _hits.Add((first, end));
                    AddRange(column, first, end, width);
                }
                else if (_firstRow < _endRow && (first == _firstRow || first == _endRow))
                {
                    // The alternate row is outside the glyph. A grid-fitted hook can approach zero
                    // vertical thickness here. Its horizontal extent supplies coverage in the inner row.
                    _misses.Add((first, first == _endRow ? first - 1 : first, 1));
                }
                else _misses.Add((first, y <= first ? first - 1 : first, y - start));
            }

            // Adapt OpenType scan conversion rule 3 for grayscale. Both neighboring centers
            // must be empty. For interior dropouts, thickness is linear across this slice,
            // so evaluating it at the midpoint integrates its area.
            var nextHit = 0;
            var lastRow = -1;
            var used = 0.0;
            foreach (var miss in _misses)
            {
                while (nextHit < _hits.Count && _hits[nextHit].End <= miss.Gap - 1) nextHit++;
                if (nextHit < _hits.Count && _hits[nextHit].First <= miss.Gap) continue;
                if (lastRow != miss.Row)
                {
                    lastRow = miss.Row;
                    used = 0;
                }
                var amount = Math.Min(miss.Thickness, 1 - used);
                AddRange(column, miss.Row, miss.Row + 1, width * amount);
                used += amount;
            }
        }

        // Store differences so that a tall resolved stem costs two writes per slice.
        private static void AddRange(Span<double> column, int start, int end, double value)
        {
            column[start] += value;
            if (end < column.Length) column[end] -= value;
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
