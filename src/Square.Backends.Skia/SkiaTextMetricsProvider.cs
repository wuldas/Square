using System.Runtime.CompilerServices;
using System.Text;
using SkiaSharp;
using SkiaSharp.HarfBuzz;
using Square.Graphics;
using Square.Text;
using Square.Text.Glyph;

namespace Square.Backends.Skia;

internal sealed class SkiaTextMetricsProvider : ITextLayoutProvider, IShapingFontSource<SKTypeface>
{
    private readonly Dictionary<FontKey, FontMetrics> _fontMetrics = [];
    private readonly Dictionary<GlyphKey, GlyphMetrics> _glyphMetrics = [];
    private readonly Dictionary<TypefaceKey, SKTypeface> _typefaces = [];
    private readonly FontCollection _fonts = FontCollection.Shared;
    private readonly object _sync = new();
    private readonly Dictionary<SKTypeface, HarfBuzzSharp.Font> _shapers = [];
    private readonly Dictionary<SKTypeface, SKFont> _coverageFonts = [];
    private readonly Dictionary<LayoutKey, PreparedParagraph?> _layouts = [];
    private readonly ConditionalWeakTable<TextLayout, InstanceParagraph> _largeLayouts = new();
    private readonly Queue<LayoutKey> _layoutOrder = [];
    private int _cachedCharacters;
    private int _fontGeneration = -1;
    private IReadOnlyList<string>? _defaultFallbacks;
    private string[]? _fallbackLanguages;
    private const int MaxCachedCharacters = 65536;

    public bool TryCreateLayout(TextLayout layout, out ITextLayoutSnapshot? snapshot)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (string.IsNullOrEmpty(layout.Text))
        {
            lock (_sync) RemoveLargeParagraph(layout);
            snapshot = null;
            return false;
        }
        lock (_sync)
        {
            var paragraph = GetParagraph(layout);
            snapshot = paragraph?.Layout;
            return paragraph != null;
        }
    }

    internal bool TryDraw(TextLayout layout, SKCanvas canvas, Point origin, SKPaint paint, float dpiScale)
    {
        lock (_sync)
        {
            var paragraph = GetParagraph(layout);
            if (paragraph == null) return false;
            if (paragraph.Blob is { } blob)
                canvas.DrawText(blob, origin.X, paragraph.Layout.SnapOriginY(origin.Y, dpiScale), paint);
            return true;
        }
    }

    private PreparedParagraph? GetParagraph(TextLayout layout)
    {
        EnsureFontsCurrent();
        var key = new LayoutKey(layout.Text, FontKey.From(layout.Font), layout.MaxSize.Width,
            layout.Alignment, layout.Direction, layout.UnicodeBidi, layout.LineHeight, layout.WrappingOptions);
        if (_largeLayouts.TryGetValue(layout, out var previousInstance))
        {
            if (previousInstance.Key == key) return previousInstance.Paragraph;
            RemoveLargeParagraph(layout);
        }
        var large = layout.Text.Length > MaxCachedCharacters;
        if (!large && _layouts.TryGetValue(key, out var cached)) return cached;
        var metrics = GetFontMetrics(layout.Font, key.Font);
        var shaped = ShapedParagraph<SKTypeface>.Shape(layout, this, metrics);
        var paragraph = shaped == null ? null : new PreparedParagraph(shaped, BuildBlob(shaped, layout.Font.Size));
        if (large)
        {
            _largeLayouts.Add(layout, new InstanceParagraph(key, paragraph));
            return paragraph;
        }
        while (_layouts.Count >= 128 || _cachedCharacters + layout.Text.Length > MaxCachedCharacters)
        {
            var oldest = _layoutOrder.Dequeue();
            _layouts.Remove(oldest, out var previous);
            previous?.Blob?.Dispose();
            _cachedCharacters -= oldest.Text.Length;
        }
        _layouts.Add(key, paragraph);
        _layoutOrder.Enqueue(key);
        _cachedCharacters += layout.Text.Length;
        return paragraph;
    }

    private void RemoveLargeParagraph(TextLayout layout)
    {
        if (_largeLayouts.Remove(layout, out var entry)) entry.Paragraph?.Blob?.Dispose();
    }

    private void EnsureFontsCurrent()
    {
        var generation = _fonts.CustomGeneration;
        var fallbacks = FontManager.Instance.DefaultFallbackFamilies;
        var locale = FontCollection.FallbackLocale;
        if (generation == _fontGeneration && ReferenceEquals(fallbacks, _defaultFallbacks) && locale == _fallbackLanguages?[0]) return;
        foreach (var entry in _largeLayouts) entry.Value.Paragraph?.Blob?.Dispose();
        _largeLayouts.Clear();
        foreach (var layout in _layouts.Values) layout?.Blob?.Dispose();
        _layoutOrder.Clear();
        _layouts.Clear();
        _cachedCharacters = 0;
        foreach (var shaper in _shapers.Values) shaper.Dispose();
        _shapers.Clear();
        foreach (var font in _coverageFonts.Values) font.Dispose();
        _coverageFonts.Clear();
        _typefaces.Clear();
        _glyphMetrics.Clear();
        _fontMetrics.Clear();
        _fontGeneration = generation;
        _defaultFallbacks = fallbacks;
        _fallbackLanguages = locale == null ? null : [locale];
    }

    public bool TryGetFontMetrics(Font font, out FontMetrics metrics)
    {
        lock (_sync)
        {
            EnsureFontsCurrent();
            metrics = GetFontMetrics(font, FontKey.From(font));
            return true;
        }
    }

    private FontMetrics GetFontMetrics(Font font, FontKey key)
    {
        if (_fontMetrics.TryGetValue(key, out var cached)) return cached;
        using var skFont = CreateFont(FindTypeface(font.Family, font), font.Size);
        var m = skFont.Metrics;
        return _fontMetrics[key] = new FontMetrics(m.Top, m.Ascent, m.Descent, m.Bottom, m.Leading);
    }

    public bool TryGetGlyphMetrics(Font font, Rune rune, out GlyphMetrics metrics)
    {
        var key = new GlyphKey(FontKey.From(font), rune.Value);
        lock (_sync)
        {
            EnsureFontsCurrent();
            if (_glyphMetrics.TryGetValue(key, out metrics)) return true;
            using var skFont = CreateFont(ResolveTypeface(font, rune.ToString()), font.Size);
            Span<int> codePoints = [rune.Value];
            Span<ushort> glyphs = stackalloc ushort[1];
            skFont.GetGlyphs(codePoints, glyphs);
            Span<float> widths = stackalloc float[1];
            Span<SKRect> bounds = stackalloc SKRect[1];
            skFont.GetGlyphWidths(glyphs, widths, bounds, null);
            var boundsValue = bounds[0];
            metrics = new GlyphMetrics(
                Math.Max(0, widths[0]),
                new Rect(
                    boundsValue.Left,
                    boundsValue.Top,
                    Math.Max(0, boundsValue.Width),
                    Math.Max(0, boundsValue.Height)));
            _glyphMetrics[key] = metrics;
            return true;
        }
    }

    // Pick one face for the whole grapheme, including its combining marks.
    internal SKTypeface ResolveTypeface(Font font, ReadOnlySpan<char> grapheme)
    {
        var primary = FindTypeface(font.Family, font);
        if (Covers(primary, grapheme)) return primary;
        foreach (var family in font.FallbackFamilies)
        {
            var candidate = FindTypeface(family, font);
            if (Covers(candidate, grapheme)) return candidate;
        }
        foreach (var family in _defaultFallbacks!)
        {
            var candidate = FindTypeface(family, font);
            if (Covers(candidate, grapheme)) return candidate;
        }
        if (_fonts.IsCustomFamily(font.Family)) return primary;
        foreach (var rune in grapheme.EnumerateRunes())
        {
            if (CoverageFont(primary).ContainsGlyph(rune.Value)) continue;
            var fallback = FindTypeface(font.Family, font, rune.Value);
            if (Covers(fallback, grapheme)) return fallback;
        }
        return primary;
    }

    internal SKFont CreateFontForText(Font font, string text)
    {
        lock (_sync)
        {
            EnsureFontsCurrent();
            return CreateFont(ResolveTypeface(font, text), font.Size);
        }
    }

    private SKFont CoverageFont(SKTypeface face)
    {
        if (!_coverageFonts.TryGetValue(face, out var font)) _coverageFonts[face] = font = new SKFont(face);
        return font;
    }

    private bool Covers(SKTypeface face, ReadOnlySpan<char> grapheme)
    {
        var font = CoverageFont(face);
        foreach (var rune in grapheme.EnumerateRunes())
        {
            // Joiners and variation selectors are interpreted during shaping.
            if (rune.Value is 0x200c or 0x200d or >= 0xfe00 and <= 0xfe0f or >= 0xe0100 and <= 0xe01ef) continue;
            if (!font.ContainsGlyph(rune.Value)) return false;
        }
        return true;
    }

    private SKTypeface FindTypeface(string family, Font font, int? codePoint = null)
    {
        family = ResolveFamily(family);
        var key = new TypefaceKey(family, font.Weight, font.Style, codePoint);
        if (_typefaces.TryGetValue(key, out var cached)) return cached;
        var customFace = _fonts.ResolveCustomFace(family, font.Weight, font.Style);
        SKTypeface? typeface;
        if (customFace?.GetData() is { } data)
        {
            using var skData = SKData.CreateCopy(data);
            // FontFace loads face zero in a TTC. Its STB offset is a byte offset, not a face index.
            typeface = SKTypeface.FromData(skData);
        }
        else
        {
            using var style = CreateStyle(font);
            typeface = codePoint is int value ? SKFontManager.Default.MatchCharacter(family, style, _fallbackLanguages, value)
                : SKTypeface.FromFamilyName(family, style);
        }
        return _typefaces[key] = typeface ?? SKTypeface.Default;
    }

    internal HarfBuzzSharp.Font? GetShaper(SKTypeface typeface)
    {
        if (_shapers.TryGetValue(typeface, out var shaper)) return shaper;
        var stream = typeface.OpenStream(out var index);
        if (stream == null) return null;
        // ToHarfBuzzBlob owns a memory-backed stream and copies other streams.
        var copied = stream.GetMemoryBase() == IntPtr.Zero;
        using var blob = stream.ToHarfBuzzBlob();
        if (copied) stream.Dispose();
        using var face = new HarfBuzzSharp.Face(blob, index);
        shaper = new HarfBuzzSharp.Font(face);
        var scale = ShapedParagraph<SKTypeface>.ShapingScale;
        shaper.SetScale(scale, scale);
        shaper.SetFunctionsOpenType();
        if (_shapers.Count >= 32)
        {
            foreach (var old in _shapers.Values) old.Dispose();
            _shapers.Clear();
        }
        return _shapers[typeface] = shaper;
    }

    internal static SKFont CreateFont(SKTypeface typeface, float size) =>
        new(typeface, Math.Max(1, size))
        {
            Edging = SKFontEdging.Antialias,
            Hinting = SKFontHinting.Normal,
            Subpixel = true,
            LinearMetrics = true
        };

    SKTypeface IShapingFontSource<SKTypeface>.ResolveTypeface(Font font, ReadOnlySpan<char> grapheme) =>
        ResolveTypeface(font, grapheme);

    HarfBuzzSharp.Font? IShapingFontSource<SKTypeface>.GetShaper(SKTypeface face) => GetShaper(face);

    void IShapingFontSource<SKTypeface>.GetGlyphBounds(SKTypeface face, float size, ReadOnlySpan<ushort> glyphs,
        Span<Rect> bounds)
    {
        using var font = CreateFont(face, size);
        Span<SKRect> nativeBounds = glyphs.Length <= 128 ? stackalloc SKRect[glyphs.Length] : new SKRect[glyphs.Length];
        font.GetGlyphWidths(glyphs, Span<float>.Empty, nativeBounds, null);
        for (var i = 0; i < bounds.Length; i++)
        {
            var rect = nativeBounds[i];
            bounds[i] = new Rect(rect.Left, rect.Top, rect.Width, rect.Height);
        }
    }

    private static SKTextBlob? BuildBlob(ShapedParagraph<SKTypeface> paragraph, float size)
    {
        using var builder = new SKTextBlobBuilder();
        var glyphs = paragraph.Glyphs;
        for (var start = 0; start < glyphs.Count;)
        {
            var face = glyphs[start].Face;
            var end = start + 1;
            while (end < glyphs.Count && ReferenceEquals(glyphs[end].Face, face)) end++;
            using var font = CreateFont(face, size);
            var run = builder.AllocatePositionedRun(font, end - start);
            for (var i = start; i < end; i++)
            {
                var glyph = glyphs[i];
                run.Glyphs[i - start] = glyph.Index;
                run.Positions[i - start] = new SKPoint(glyph.Origin.X, glyph.Origin.Y);
            }
            start = end;
        }
        return builder.Build();
    }

    private sealed record PreparedParagraph(ShapedParagraph<SKTypeface> Layout, SKTextBlob? Blob);
    private sealed record InstanceParagraph(LayoutKey Key, PreparedParagraph? Paragraph);

    private static string ResolveFamily(string family) => family.ToLowerInvariant() switch
    {
        "sans-serif" or "system-ui" or "ui-sans-serif" => OperatingSystem.IsWindows() ? "Segoe UI" : "DejaVu Sans",
        "serif" or "ui-serif" => OperatingSystem.IsWindows() ? "Times New Roman" : "DejaVu Serif",
        "monospace" or "ui-monospace" => OperatingSystem.IsWindows() ? "Consolas" : "DejaVu Sans Mono",
        _ => family
    };

    private static SKFontStyle CreateStyle(Font font) => new(
        (int)font.Weight,
        (int)SKFontStyleWidth.Normal,
        font.Style == FontStyle.Normal ? SKFontStyleSlant.Upright : SKFontStyleSlant.Italic);

    private readonly record struct FontKey(string Family, float Size, FontWeight Weight, FontStyle Style, string Fallbacks)
    {
        internal static FontKey From(Font font) => new(font.Family, font.Size, font.Weight, font.Style,
            string.Join('\0', font.FallbackFamilies));
    }

    private readonly record struct LayoutKey(string Text, FontKey Font, float Width, TextAlignment Alignment,
        BidiDirection Direction, BidiTextMode Bidi, float LineHeight, TextWrappingOptions Options);
    private readonly record struct GlyphKey(FontKey Font, int CodePoint);
    private readonly record struct TypefaceKey(string Family, FontWeight Weight, FontStyle Style, int? CodePoint);
}
