using System.Globalization;
using System.Text;
using HarfBuzzSharp;
using Square.Graphics;
using Buffer = HarfBuzzSharp.Buffer;
using Font = Square.Graphics.Font;

namespace Square.Text;

internal interface IShapingFontSource<TFace> where TFace : class
{
    TFace? ResolveTypeface(Font font, ReadOnlySpan<char> grapheme);
    HarfBuzzSharp.Font? GetShaper(TFace face);
    bool HasColorGlyphs(TFace face) => false;
    void GetGlyphBounds(TFace face, float size, ReadOnlySpan<ushort> glyphs, Span<Rect> bounds);
}

internal readonly record struct PositionedGlyph<TFace>(TFace Face, ushort Index, Point Origin) where TFace : class;

internal readonly record struct ColorGlyphCluster(int FirstGlyph, int GlyphCount, int Start, int End,
    Point BaselineOrigin, BidiDirection Direction);

internal sealed class ShapedParagraph<TFace> : ITextLayoutSnapshot where TFace : class
{
    // SkiaSharp 4.150.1, SKShaper.cs:26-29, 74-95. Convert the 512-unit OpenType positions to y-down CSS pixels.
    internal const int ShapingScale = 512;
    private static readonly Feature[] DisableLigatures = [Feature.Parse("liga=0")];
    // Blend2D 0.21.2 fonttagdatainfo.cpp defaults for its latn / DFLT lookup plan.
    private static readonly Feature[] BlendFeatures = Array.ConvertAll(
        "calt clig cpsp kern liga opbd rvrn ccmp=0 locl=0 mark=0 mkmk=0 rlig=0 curs=0 rclt=0".Split(' '), Feature.Parse);
    private static readonly Feature[] SpacedBlendFeatures = [.. BlendFeatures, Feature.Parse("liga=0")];
    private static readonly Language DefaultOpenTypeLanguage = new("und");
    private readonly float[] _lineOrigins;

    private ShapedParagraph(Size size, Rect inkBounds, TextLayoutLine[] lines, float[] lineOrigins,
        List<PositionedGlyph<TFace>> glyphs, List<ColorGlyphCluster> colorClusters)
        => (Size, InkBounds, Lines, _lineOrigins, Glyphs, ColorClusters) =
            (size, inkBounds, lines, lineOrigins, glyphs, colorClusters);

    public Size Size { get; }
    public Rect InkBounds { get; }
    public IReadOnlyList<TextLayoutLine> Lines { get; }
    internal IReadOnlyList<PositionedGlyph<TFace>> Glyphs { get; }
    internal IReadOnlyList<ColorGlyphCluster> ColorClusters { get; }

    internal float SnapOriginY(float originY, float dpiScale)
    {
        // Snap the paragraph's first baseline as a unit. Keep shaped offsets (including marks) fractional.
        var baseline = Lines[0].Baseline;
        return MathF.Round((originY + baseline) * dpiScale) / dpiScale - baseline;
    }

    internal static ShapedParagraph<TFace>? Shape(TextLayout layout, IShapingFontSource<TFace> provider, FontMetrics metrics) =>
        Shape(layout, provider, metrics, blendText: false);

    internal static ShapedParagraph<TFace>? Shape(TextLayout layout, IShapingFontSource<TFace> provider, FontMetrics metrics,
        bool blendText)
    {
        var tokens = TextWrapping.CreateTokens(layout.Text, layout.WrappingOptions, static (_, _) => 0);
        var clusters = new List<Cluster>(tokens.Count);
        var paragraphCount = 1;
        for (var start = 0; start < tokens.Count;)
        {
            var end = start;
            while (end < tokens.Count && !tokens[end].ForceBreak) end++;
            if (end > start && !ShapeParagraph(layout, provider, tokens, start, end, clusters, blendText)) return null;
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
        var glyphs = new List<PositionedGlyph<TFace>>(tokens.Count);
        var colorClusters = new List<ColorGlyphCluster>();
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
            var boxes = PositionLine(visual, glyphs, colorClusters, x, top, lineHeight, baseline,
                layout.LetterSpacing, ref ink);
            lines[i] = new TextLayoutLine(range.StartOffset, range.EndOffset, range.Width, lineHeight, baseline, boxes)
                { Top = top };
            width = Math.Max(width, range.Width + layout.GetLineIndent(i));
        }
        if (ranges.Count > paragraphCount) width = layout.MaxSize.Width;
        return new ShapedParagraph<TFace>(new Size(width, lines.Length * lineHeight), ink, lines, origins, glyphs, colorClusters);
    }

    private static bool ShapeParagraph(TextLayout layout, IShapingFontSource<TFace> provider,
        IReadOnlyList<TextWrapToken> tokens, int start, int end, List<Cluster> clusters, bool blendText)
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
        // Long Latin paragraphs usually reuse a small alphabet in the same font and fallback list.
        var asciiFaces = text.Length >= 128 ? new TFace?[128] : null;
        var runStart = 0;
        TFace? face = null;
        var script = Script.Common;
        for (var offset = 0; offset < text.Length;)
        {
            var length = StringInfo.GetNextTextElementLength(text.AsSpan(offset));
            Array.Fill(graphemeAt, offset, offset, length);
            var grapheme = text.AsSpan(offset, length);
            var nextFace = asciiFaces != null && length == 1 && char.IsAscii(grapheme[0])
                ? asciiFaces[grapheme[0]] ??= provider.ResolveTypeface(layout.Font, grapheme)
                : provider.ResolveTypeface(layout.Font, grapheme);
            if (nextFace == null) return false;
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
            var order = runAt[runStart];
            var direction = bidi.VisualRuns[order].Direction;
            var blendPlan = blendText && direction == BidiDirection.Ltr && UsesBlendPlan(script) &&
                !provider.HasColorGlyphs(face!) && !ContainsJoinerOrVariant(text.AsSpan(runStart, limit - runStart));
            if (blendPlan && face is Glyph.FontEntry entry && entry.AcquireFontInfo() is { } info &&
                info.BlendLayout.Value.TryShape(info, text.AsSpan(runStart, limit - runStart), runStart,
                    layout.LetterSpacing > 0, out var ids, out var advances))
            {
                ReadGlyphClusters(ids, advances, provider, face, graphemeAt, source, limit, order, direction,
                    layout, clusters, Math.Max(1, layout.Font.Size) / info.UnitsPerEm);
                return true;
            }
            var shaper = provider.GetShaper(face!);
            if (shaper == null) return false;
            using var buffer = new Buffer();
            buffer.AddUtf16(text, runStart, limit - runStart);
            buffer.Direction = direction == BidiDirection.Rtl ? Direction.RightToLeft : Direction.LeftToRight;
            buffer.GuessSegmentProperties();
            Feature[] features = layout.LetterSpacing > 0 ? DisableLigatures : [];
            if (blendPlan)
            {
                buffer.Script = Script.Latin;
                buffer.Language = DefaultOpenTypeLanguage;
                features = layout.LetterSpacing > 0 ? SpacedBlendFeatures : BlendFeatures;
            }
            shaper.Shape(buffer, features);
            var units = ShapingScale;
            if (blendText) shaper.GetScale(out units, out _);
            ReadGlyphClusters(buffer.GetGlyphInfoSpan(), buffer.GetGlyphPositionSpan(), provider, face!, graphemeAt, source, limit, order, direction, layout, clusters,
                Math.Max(1, layout.Font.Size) / units);
            return true;
        }
    }

    private static bool IsSpecificScript(Script script) =>
        !script.Equals(Script.Common) && !script.Equals(Script.Inherited) && !script.Equals(Script.Unknown);

    private static bool UsesBlendPlan(Script script) => script.Equals(Script.Common) || script.Equals(Script.Latin) ||
        script.Equals(Script.Greek) || script.Equals(Script.Cyrillic) || script.Equals(Script.Han) ||
        script.Equals(Script.Hiragana) || script.Equals(Script.Katakana);

    private static bool ContainsJoinerOrVariant(ReadOnlySpan<char> text)
    {
        foreach (var rune in text.EnumerateRunes())
            if (rune.Value is 0x200c or 0x200d or >= 0xfe00 and <= 0xfe0f or >= 0xe0100 and <= 0xe01ef) return true;
        return false;
    }

    private static void ReadGlyphClusters(ReadOnlySpan<GlyphInfo> infos, ReadOnlySpan<GlyphPosition> positions,
        IShapingFontSource<TFace> provider, TFace face, int[] graphemeAt,
        List<TextWrapToken> source, int runEnd, int visualOrder, BidiDirection direction, TextLayout layout,
        List<Cluster> clusters, float scale)
    {
        var run = new GlyphRun(face, provider.HasColorGlyphs(face), new ushort[infos.Length], new Point[infos.Length], new Rect[infos.Length]);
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
                run.Offsets[i] = new Point(advance + position.XOffset * scale, -position.YOffset * scale);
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
        provider.GetGlyphBounds(face, layout.Font.Size, run.Glyphs, run.Bounds);
        if (direction == BidiDirection.Rtl) clusters.Reverse(firstCluster, clusters.Count - firstCluster);
    }

    private static int CompareVisualOrder(Cluster a, Cluster b)
    {
        var order = a.VisualRun.CompareTo(b.VisualRun);
        if (order != 0) return order;
        return a.Direction == BidiDirection.Rtl ? b.Token.Start.CompareTo(a.Token.Start) : a.Token.Start.CompareTo(b.Token.Start);
    }

    private static TextLayoutCluster[] PositionLine(List<Cluster> visual, List<PositionedGlyph<TFace>> glyphs,
        List<ColorGlyphCluster> colorClusters, float x, float top, float height, float baseline, float letterSpacing, ref Rect ink)
    {
        var boxes = new TextLayoutCluster[visual.Count];
        for (var i = 0; i < visual.Count; i++)
        {
            var cluster = visual[i];
            var token = cluster.Token;
            var run = cluster.Run!;
            if (run.HasColorGlyphs)
                colorClusters.Add(new ColorGlyphCluster(glyphs.Count, cluster.GlyphCount, token.Start, token.End,
                    new Point(x + letterSpacing / 2, top + baseline), cluster.Direction));
            var clusterInk = Rect.Empty;
            for (var glyphIndex = cluster.FirstGlyph; glyphIndex < cluster.FirstGlyph + cluster.GlyphCount; glyphIndex++)
            {
                var offset = run.Offsets[glyphIndex];
                var point = new Point(x + letterSpacing / 2 + offset.X, top + baseline + offset.Y);
                glyphs.Add(new PositionedGlyph<TFace>(run.Face, run.Glyphs[glyphIndex], point));
                var bounds = run.Bounds[glyphIndex];
                if (bounds.IsEmpty) continue;
                var rect = bounds.Offset(point.X, point.Y);
                clusterInk = clusterInk.IsEmpty ? rect : Rect.Union(clusterInk, rect);
            }
            if (!clusterInk.IsEmpty) ink = ink.IsEmpty ? clusterInk : Rect.Union(ink, clusterInk);
            boxes[i] = new TextLayoutCluster(token.Start, token.End, token.Rune,
                new Rect(x, top, token.Advance, height), cluster.Direction) { InkBounds = clusterInk };
            x += token.Advance;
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

    private sealed record GlyphRun(TFace Face, bool HasColorGlyphs, ushort[] Glyphs, Point[] Offsets, Rect[] Bounds);
    private readonly record struct Cluster(TextWrapToken Token, GlyphRun? Run, int FirstGlyph, int GlyphCount,
        int VisualRun, BidiDirection Direction);
}
