using System.Runtime.CompilerServices;
using System.Text;
using Square.Graphics;
using Square.Text.Glyph;
using StbTrueTypeSharp;

namespace Square.Text;

internal sealed class OpenTypeTextLayoutProvider : ITextLayoutProvider, IShapingFontSource<FontEntry>
{
    internal static OpenTypeTextLayoutProvider Shared { get; } = new();

    private const int MaxCachedCharacters = 65536;
    private readonly object _gate = new();
    private readonly FontCollection _fonts = FontCollection.Shared;
    private readonly Dictionary<LayoutKey, ShapedParagraph<FontEntry>?> _layouts = [];
    private readonly ConditionalWeakTable<TextLayout, InstanceLayout> _largeLayouts = new();
    private readonly Queue<LayoutKey> _order = [];
    private readonly Dictionary<FontEntry, HarfBuzzSharp.Font> _shapers = [];
    private readonly Dictionary<(FontEntry Face, ushort Index, float Size, float SubpixelX), RasterizedGlyph?> _coverage = [];
    private int _coverageBytes;
    private int _cachedCharacters;
    private int _fontGeneration = -1;
    private IReadOnlyList<string>? _defaultFallbacks;

    internal static ShapedParagraph<FontEntry>? GetParagraph(TextLayout layout) =>
        layout.TryGetAuthoritativeSnapshot(out var snapshot) ? snapshot as ShapedParagraph<FontEntry> : null;

    internal static Point GetMaskPosition(Point physicalOrigin, out float subpixelX)
    {
        // SkGlyphRunPainter.cpp:120–150 and SkGlyph.h:51–70. A horizontal mask has four x phases.
        var phasedX = MathF.Floor((physicalOrigin.X + 0.125f) * 4) * 0.25f;
        var pixelX = MathF.Floor(phasedX);
        subpixelX = phasedX - pixelX;
        return new Point(pixelX, MathF.Floor(physicalOrigin.Y + 0.5f));
    }

    internal RasterizedGlyph? Rasterize(FontEntry face, ushort index, float physicalSize, float subpixelX = 0)
    {
        const int byteLimit = 4 * 1024 * 1024;
        lock (_gate)
        {
            var key = (face, index, physicalSize, subpixelX);
            if (_coverage.TryGetValue(key, out var cached)) return cached;
            var result = StbGlyphRasterizer.RasterizeGlyph(face, physicalSize, index, subpixelX);
            var bytes = result?.Coverage.Length ?? 0;
            if (bytes > byteLimit) return result;
            if (_coverage.Count >= 1024 || _coverageBytes > byteLimit - bytes)
            {
                _coverage.Clear();
                _coverageBytes = 0;
            }
            _coverage.Add(key, result);
            _coverageBytes += bytes;
            return result;
        }
    }

    public bool TryCreateLayout(TextLayout layout, out ITextLayoutSnapshot? snapshot)
    {
        snapshot = null;
        if (string.IsNullOrEmpty(layout.Text))
        {
            _largeLayouts.Remove(layout);
            return false;
        }
        lock (_gate)
        {
            EnsureFontsCurrent();
            var key = new LayoutKey(layout.Text, layout.Font.Family, layout.Font.Size, layout.Font.Weight,
                layout.Font.Style, layout.Font.UseLiteralFamily, string.Join('\0', layout.Font.FallbackFamilies),
                layout.MaxSize.Width, layout.Alignment, layout.Direction, layout.UnicodeBidi,
                layout.LineHeight, layout.WrappingOptions);
            var large = layout.Text.Length > MaxCachedCharacters;
            if (_largeLayouts.TryGetValue(layout, out var previous))
            {
                if (previous.Key == key)
                {
                    snapshot = previous.Paragraph;
                    return snapshot != null;
                }
                _largeLayouts.Remove(layout);
            }
            if (!large && _layouts.TryGetValue(key, out var cached))
            {
                snapshot = cached;
                return snapshot != null;
            }
            var paragraph = TryGetFontMetrics(layout.Font, out var metrics)
                ? ShapedParagraph<FontEntry>.Shape(layout, this, metrics) : null;
            if (large) _largeLayouts.Add(layout, new InstanceLayout(key, paragraph));
            else
            {
                while (_layouts.Count >= 128 || _cachedCharacters + layout.Text.Length > MaxCachedCharacters)
                {
                    var oldest = _order.Dequeue();
                    _layouts.Remove(oldest);
                    _cachedCharacters -= oldest.Text.Length;
                }
                _layouts.Add(key, paragraph);
                _order.Enqueue(key);
                _cachedCharacters += layout.Text.Length;
            }
            snapshot = paragraph;
            return snapshot != null;
        }
    }

    private void EnsureFontsCurrent()
    {
        var generation = _fonts.CustomGeneration;
        var fallbacks = FontManager.Instance.DefaultFallbackFamilies;
        if (generation == _fontGeneration && ReferenceEquals(fallbacks, _defaultFallbacks)) return;
        _layouts.Clear();
        _largeLayouts.Clear();
        _order.Clear();
        _cachedCharacters = 0;
        _coverage.Clear();
        _coverageBytes = 0;
        foreach (var shaper in _shapers.Values) shaper.Dispose();
        _shapers.Clear();
        _fontGeneration = generation;
        _defaultFallbacks = fallbacks;
    }

    public bool TryGetFontMetrics(Font font, out FontMetrics metrics)
    {
        var primary = ResolvePrimary(font);
        if (primary != null) return primary.TryGetFontMetrics(Math.Max(1, font.Size), out metrics);
        metrics = default;
        return false;
    }

    public bool TryGetGlyphMetrics(Font font, Rune rune, out GlyphMetrics metrics)
    {
        // Nominal metrics remain available for glyphs that use the existing platform path.
        return SystemTextMeasurementRegistration.MetricsProvider.TryGetGlyphMetrics(font, rune, out metrics);
    }

    private FontEntry? ResolvePrimary(Font font) => _fonts.ResolveFace(
        font.UseLiteralFamily ? font.Family : SystemGlyphRasterizer.ResolveGenericFontFamily(font.Family),
        font.Weight, font.Style);

    FontEntry? IShapingFontSource<FontEntry>.ResolveTypeface(Font font, ReadOnlySpan<char> grapheme)
    {
        var primary = ResolvePrimary(font);
        if (Covers(primary, grapheme)) return primary;
        foreach (var family in font.FallbackFamilies)
        {
            var candidate = _fonts.ResolveFace(family, font.Weight, font.Style);
            if (Covers(candidate, grapheme)) return candidate;
        }
        foreach (var family in _defaultFallbacks!)
        {
            var candidate = _fonts.ResolveFace(SystemGlyphRasterizer.ResolveGenericFontFamily(family), font.Weight, font.Style);
            if (Covers(candidate, grapheme)) return candidate;
        }
        if (primary == null) return null;
        var isCustom = _fonts.IsCustomFamily(primary.Family);
        foreach (var rune in grapheme.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) == System.Globalization.UnicodeCategory.PrivateUse) return null;
            if (isCustom) continue;
            var candidate = _fonts.ResolveGlyph(font, rune, allowSystemFallback: true);
            if (candidate != null)
            {
                var styled = _fonts.ResolveFace(candidate.Family, font.Weight, font.Style) ?? candidate;
                if (Covers(styled, grapheme)) return styled;
            }
        }
        // Match Skia's missing-glyph advance for explicitly loaded faces after their fallback list is exhausted.
        return isCustom ? primary : null;
    }

    private static bool Covers(FontEntry? entry, ReadOnlySpan<char> grapheme)
    {
        if (entry?.AcquireFontInfo() is not { } info) return false;
        foreach (var rune in grapheme.EnumerateRunes())
        {
            if (rune.Value is 0x200c or 0x200d or >= 0xfe00 and <= 0xfe0f or >= 0xe0100 and <= 0xe01ef) continue;
            if (StbTrueType.stbtt_FindGlyphIndex(info, rune.Value) == 0) return false;
        }
        return true;
    }

    unsafe HarfBuzzSharp.Font? IShapingFontSource<FontEntry>.GetShaper(FontEntry face)
    {
        if (_shapers.TryGetValue(face, out var existing)) return existing;
        if (face.GetData() is not { } bytes) return null;
        HarfBuzzSharp.Font shaper;
        fixed (byte* data = bytes)
        {
            // A cached font needs storage owned by HarfBuzz after the managed array is unpinned.
            using var blob = new HarfBuzzSharp.Blob((IntPtr)data, bytes.Length, HarfBuzzSharp.MemoryMode.Duplicate);
            using var nativeFace = new HarfBuzzSharp.Face(blob, face.GetFaceIndex(bytes));
            face.HasColorGlyphs = nativeFace.HasPalettes || nativeFace.HasColorPng || nativeFace.HasColorSvg;
            shaper = new HarfBuzzSharp.Font(nativeFace);
        }
        var scale = ShapedParagraph<FontEntry>.ShapingScale;
        shaper.SetScale(scale, scale);
        shaper.SetFunctionsOpenType();
        if (_shapers.Count >= 32)
        {
            foreach (var old in _shapers.Values) old.Dispose();
            _shapers.Clear();
        }
        _shapers.Add(face, shaper);
        return shaper;
    }

    bool IShapingFontSource<FontEntry>.HasColorGlyphs(FontEntry face) => face.HasColorGlyphs;

    unsafe void IShapingFontSource<FontEntry>.GetGlyphBounds(FontEntry face, float size, ReadOnlySpan<ushort> glyphs,
        Span<Rect> bounds)
    {
        var info = face.AcquireFontInfo()!;
        var scale = StbTrueType.stbtt_ScaleForMappingEmToPixels(info, Math.Max(1, size));
        for (var i = 0; i < glyphs.Length; i++)
        {
            int left, bottom, right, top;
            if (StbTrueType.stbtt_GetGlyphBox(info, glyphs[i], &left, &bottom, &right, &top) != 0)
                bounds[i] = new Rect(left * scale, -top * scale, (right - left) * scale, (top - bottom) * scale);
        }
    }

    private readonly record struct LayoutKey(string Text, string Family, float Size, FontWeight Weight, FontStyle Style,
        bool LiteralFamily, string Fallbacks, float Width, TextAlignment Alignment, BidiDirection Direction,
        BidiTextMode Bidi, float LineHeight, TextWrappingOptions Options);

    private sealed record InstanceLayout(LayoutKey Key, ShapedParagraph<FontEntry>? Paragraph);
}
