using System.Globalization;
using System.Text;
using HarfBuzzSharp;
using SkiaSharp;
using Square.Graphics;
using Buffer = HarfBuzzSharp.Buffer;

namespace Square.Backends.Skia;

internal sealed class SkiaParagraph : ITextLayoutSnapshot
{
    private static readonly Feature[] DisableLigatures = [Feature.Parse("liga=0")];
    private SKTextBlob? _blob;
    private readonly float[] _lineOrigins;

    private SkiaParagraph(Size size, Rect inkBounds, TextLayoutLine[] lines, float[] lineOrigins, SKTextBlob? blob)
        => (Size, InkBounds, Lines, _lineOrigins, _blob) = (size, inkBounds, lines, lineOrigins, blob);

    public Size Size { get; }
    public Rect InkBounds { get; }
    public IReadOnlyList<TextLayoutLine> Lines { get; }

    internal void Draw(SKCanvas canvas, Point origin, SKPaint paint, float dpiScale)
    {
        if (_blob == null) return;
        // Snap the paragraph's first baseline as a unit. Keep shaped offsets (including marks) fractional.
        var baseline = Lines[0].Baseline;
        var y = MathF.Round((origin.Y + baseline) * dpiScale) / dpiScale - baseline;
        canvas.DrawText(_blob, origin.X, y, paint);
    }

    // The provider owns the native blob. Published snapshots keep their managed geometry after eviction.
    internal void ReleaseBlob() { _blob?.Dispose(); _blob = null; }

    internal static SkiaParagraph? Shape(TextLayout layout, SkiaTextMetricsProvider provider, FontMetrics metrics)
    {
        var tokens = TextWrapping.CreateTokens(layout.Text, layout.WrappingOptions, static (_, _) => 0);
        var clusters = new List<Cluster>(tokens.Count);
        var paragraphCount = 1;
        for (var start = 0; start < tokens.Count;)
        {
            var end = start;
            while (end < tokens.Count && !tokens[end].ForceBreak) end++;
            if (end > start && !ShapeParagraph(layout, provider, tokens, start, end, clusters)) return null;
            if (end == tokens.Count) break;
            clusters.Add(new Cluster(tokens[end], null, 0, 0, 0, BidiDirection.Ltr));
            paragraphCount++;
            start = end + 1;
        }

        // As in skparagraph/TextWrapper.cpp:52, wrap the shaped clusters in logical order.
        var ranges = TextWrapping.WrapClusters(clusters.Select(c => c.Token).ToArray(), layout.MaxSize.Width,
            layout.WrappingOptions);
        var lineHeight = TextMetrics.GetLineHeight(layout.Font, layout.LineHeight);
        var baseline = TextMetrics.GetBaselineOffset(metrics, lineHeight);
        using var builder = new SKTextBlobBuilder();
        var lines = new TextLayoutLine[ranges.Count];
        var origins = new float[ranges.Count];
        var ink = Rect.Empty;
        var width = 0f;
        var next = 0;
        for (var i = 0; i < ranges.Count; i++)
        {
            var range = ranges[i];
            while (next < clusters.Count && clusters[next].Token.Start < range.StartOffset) next++;
            var first = next;
            while (next < clusters.Count && clusters[next].Token.Start < range.EndOffset) next++;
            var visual = clusters.GetRange(first, next - first);
            visual.Sort(CompareVisualOrder);
            var x = origins[i] = layout.GetLineOriginX(0, i, range.Width);
            var top = i * lineHeight;
            var boxes = PositionLine(visual, builder, layout.Font.Size, x, top, lineHeight, baseline,
                layout.LetterSpacing, ref ink);
            lines[i] = new TextLayoutLine(range.StartOffset, range.EndOffset, range.Width, lineHeight, baseline, boxes)
                { Top = top };
            width = Math.Max(width, range.Width + layout.GetLineIndent(i));
        }
        if (ranges.Count > paragraphCount) width = layout.MaxSize.Width;
        return new SkiaParagraph(new Size(width, lines.Length * lineHeight), ink, lines, origins, builder.Build());
    }

    private static bool ShapeParagraph(TextLayout layout, SkiaTextMetricsProvider provider,
        IReadOnlyList<TextWrapToken> tokens, int start, int end, List<Cluster> clusters)
    {
        var builder = new StringBuilder(end - start);
        var source = new List<TextWrapToken>(end - start);
        for (var i = start; i < end; i++)
        {
            var token = tokens[i];
            builder.Append(token.Rune.ToString());
            source.Add(token);
            if (!token.Rune.IsBmp) source.Add(token);
        }
        var text = builder.ToString();
        var bidi = BidiText.Layout(text, new BidiTextOptions(layout.Direction, layout.UnicodeBidi));
        var runAt = new int[text.Length];
        for (var i = 0; i < bidi.VisualRuns.Count; i++)
        {
            var run = bidi.VisualRuns[i];
            Array.Fill(runAt, i, run.Start, run.Length);
        }

        var graphemeAt = new int[text.Length];
        var runStart = 0;
        SKTypeface? face = null;
        var script = Script.Common;
        for (var offset = 0; offset < text.Length;)
        {
            var length = StringInfo.GetNextTextElementLength(text.AsSpan(offset));
            Array.Fill(graphemeAt, offset, offset, length);
            var nextFace = provider.ResolveTypeface(layout.Font, text.AsSpan(offset, length));
            var nextScript = UnicodeFunctions.Default.GetScript(Rune.GetRuneAt(text, offset).Value);
            if (face != null && (nextFace != face || runAt[offset] != runAt[runStart] ||
                IsSpecificScript(nextScript) && IsSpecificScript(script) && !nextScript.Equals(script)))
            {
                if (!EmitRun(offset)) return false;
                runStart = offset;
                script = Script.Common;
            }
            face = nextFace;
            if (IsSpecificScript(nextScript)) script = nextScript;
            offset += length;
        }
        return EmitRun(text.Length);

        bool EmitRun(int limit)
        {
            var shaper = provider.GetShaper(face!);
            if (shaper == null) return false;
            var order = runAt[runStart];
            var direction = bidi.VisualRuns[order].Direction;
            using var buffer = new Buffer();
            buffer.AddUtf16(text, runStart, limit - runStart);
            buffer.Direction = direction == BidiDirection.Rtl ? Direction.RightToLeft : Direction.LeftToRight;
            buffer.GuessSegmentProperties();
            shaper.Shape(buffer, layout.LetterSpacing > 0 ? DisableLigatures : []);
            using var font = SkiaTextMetricsProvider.CreateFont(face!, layout.Font.Size);
            ReadGlyphClusters(buffer, font, face!, graphemeAt, source, limit, order, direction, layout, clusters);
            return true;
        }
    }

    private static bool IsSpecificScript(Script script) =>
        !script.Equals(Script.Common) && !script.Equals(Script.Inherited) && !script.Equals(Script.Unknown);

    private static void ReadGlyphClusters(Buffer buffer, SKFont font, SKTypeface face, int[] graphemeAt,
        List<TextWrapToken> source, int runEnd, int visualOrder, BidiDirection direction, TextLayout layout,
        List<Cluster> clusters)
    {
        var infos = buffer.GetGlyphInfoSpan();
        var positions = buffer.GetGlyphPositionSpan();
        var run = new GlyphRun(face, new ushort[infos.Length], new SKPoint[infos.Length], new SKRect[infos.Length]);
        var scale = font.Size / SkiaTextMetricsProvider.ShapingScale;
        var firstCluster = clusters.Count;
        var previousStart = runEnd;
        for (var i = 0; i < infos.Length;)
        {
            var start = graphemeAt[infos[i].Cluster];
            var firstGlyph = i;
            var advance = 0f;
            do
            {
                var position = positions[i];
                run.Glyphs[i] = (ushort)infos[i].Codepoint;
                run.Offsets[i] = new SKPoint(advance + position.XOffset * scale, -position.YOffset * scale);
                advance += position.XAdvance * scale;
                i++;
            } while (i < infos.Length && graphemeAt[infos[i].Cluster] == start);

            var end = direction == BidiDirection.Rtl ? previousStart : i == infos.Length ? runEnd : graphemeAt[infos[i].Cluster];
            previousStart = start;
            var token = source[start];
            advance += layout.LetterSpacing;
            if (Rune.IsWhiteSpace(token.Rune)) advance += layout.WordSpacing;
            token = token with { End = source[end - 1].End, Advance = Math.Max(0, advance) };
            clusters.Add(new Cluster(token, run, firstGlyph, i - firstGlyph, visualOrder, direction));
        }
        font.GetGlyphWidths(run.Glyphs, Span<float>.Empty, run.Bounds, null);
        if (direction == BidiDirection.Rtl) clusters.Reverse(firstCluster, clusters.Count - firstCluster);
    }

    private static int CompareVisualOrder(Cluster a, Cluster b)
    {
        var order = a.VisualRun.CompareTo(b.VisualRun);
        if (order != 0) return order;
        return a.Direction == BidiDirection.Rtl ? b.Token.Start.CompareTo(a.Token.Start) : a.Token.Start.CompareTo(b.Token.Start);
    }

    private static TextLayoutCluster[] PositionLine(List<Cluster> visual, SKTextBlobBuilder builder, float size,
        float x, float top, float height, float baseline, float letterSpacing, ref Rect ink)
    {
        var boxes = new TextLayoutCluster[visual.Count];
        for (var i = 0; i < visual.Count;)
        {
            var face = visual[i].Run!.Face;
            var limit = i;
            var count = 0;
            while (limit < visual.Count && visual[limit].Run!.Face == face) count += visual[limit++].GlyphCount;
            using var font = SkiaTextMetricsProvider.CreateFont(face, size);
            var buffer = builder.AllocatePositionedRun(font, count);
            var glyphs = buffer.Glyphs;
            var points = buffer.Positions;
            var output = 0;
            for (; i < limit; i++)
            {
                var cluster = visual[i];
                var token = cluster.Token;
                var run = cluster.Run!;
                var clusterInk = Rect.Empty;
                for (var g = cluster.FirstGlyph; g < cluster.FirstGlyph + cluster.GlyphCount; g++)
                {
                    var offset = run.Offsets[g];
                    var point = new SKPoint(x + letterSpacing / 2 + offset.X, top + baseline + offset.Y);
                    glyphs[output] = run.Glyphs[g];
                    points[output++] = point;
                    var bounds = run.Bounds[g];
                    if (bounds.IsEmpty) continue;
                    var rect = new Rect(point.X + bounds.Left, point.Y + bounds.Top, bounds.Width, bounds.Height);
                    clusterInk = clusterInk.IsEmpty ? rect : Rect.Union(clusterInk, rect);
                }
                if (!clusterInk.IsEmpty) ink = ink.IsEmpty ? clusterInk : Rect.Union(ink, clusterInk);
                boxes[i] = new TextLayoutCluster(token.Start, token.End, token.Rune,
                    new Rect(x, top, token.Advance, height), cluster.Direction) { InkBounds = clusterInk };
                x += token.Advance;
            }
        }
        return boxes;
    }

    public float MeasureOffset(int utf16Offset)
    {
        var i = LineAtOffset(utf16Offset, false);
        return CaretX(i, utf16Offset, false) - _lineOrigins[i];
    }

    public Point GetCaretPoint(int utf16Offset, bool trailing = false)
    {
        var i = LineAtOffset(utf16Offset, trailing);
        return new Point(CaretX(i, utf16Offset, trailing), Lines[i].Top);
    }

    private int LineAtOffset(int offset, bool trailing)
    {
        var i = 0;
        while (i + 1 < Lines.Count && Lines[i + 1].StartOffset <= offset)
        {
            if (trailing && Lines[i].EndOffset == offset) break;
            i++;
        }
        return i;
    }

    private float CaretX(int line, int offset, bool trailing)
    {
        var clusters = Lines[line].Clusters;
        if (clusters.Count == 0) return _lineOrigins[line];
        offset = Math.Max(Lines[line].StartOffset, offset);
        var preferPrevious = trailing && offset > Lines[line].StartOffset;
        var end = clusters[0];
        foreach (var cluster in clusters)
        {
            var contains = preferPrevious ? cluster.StartOffset < offset && offset <= cluster.EndOffset
                : cluster.StartOffset <= offset && offset < cluster.EndOffset;
            if (contains) return EdgeX(cluster, trailing);
            if (cluster.EndOffset > end.EndOffset) end = cluster;
        }
        return EdgeX(end, true);
    }

    private static float EdgeX(TextLayoutCluster cluster, bool trailing) =>
        trailing == (cluster.Direction == BidiDirection.Rtl) ? cluster.Bounds.Left : cluster.Bounds.Right;

    public int HitTestPoint(Point point)
    {
        var line = Lines[(int)Math.Clamp(point.Y / Lines[0].Height, 0, Lines.Count - 1)];
        foreach (var cluster in line.Clusters)
        {
            if (point.X < cluster.Bounds.Center.X)
                return cluster.Direction == BidiDirection.Rtl ? cluster.EndOffset : cluster.StartOffset;
            if (point.X < cluster.Bounds.Right)
                return cluster.Direction == BidiDirection.Rtl ? cluster.StartOffset : cluster.EndOffset;
        }
        if (line.Clusters.Count == 0) return line.StartOffset;
        var last = line.Clusters[^1];
        return last.Direction == BidiDirection.Rtl ? last.StartOffset : last.EndOffset;
    }

    public IReadOnlyList<Rect> GetSelectionRects(int start, int length)
    {
        var rects = new List<Rect>();
        if (length <= 0) return rects;
        foreach (var line in Lines)
        {
            Rect? span = null;
            foreach (var cluster in line.Clusters)
            {
                if (cluster.StartOffset < start + length && cluster.EndOffset > start)
                    span = span is { } current ? Rect.Union(current, cluster.Bounds) : cluster.Bounds;
                else if (span is { } complete) { rects.Add(complete); span = null; }
            }
            if (span is { } last) rects.Add(last);
        }
        return rects;
    }

    private sealed record GlyphRun(SKTypeface Face, ushort[] Glyphs, SKPoint[] Offsets, SKRect[] Bounds);
    private readonly record struct Cluster(TextWrapToken Token, GlyphRun? Run, int FirstGlyph, int GlyphCount,
        int VisualRun, BidiDirection Direction);
}
