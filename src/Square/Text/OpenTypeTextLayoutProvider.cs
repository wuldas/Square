using System.Runtime.CompilerServices;
using System.Text;
using Square.Graphics;
using Square.Text.Glyph;

namespace Square.Text;

internal sealed class OpenTypeTextLayoutProvider(bool blendText = false) : ITextLayoutProvider, IShapingFontSource<FontEntry>
{
    internal static OpenTypeTextLayoutProvider Shared { get; } = new();
    internal static OpenTypeTextLayoutProvider Blend2D { get; } = new(true);

    private const int MaxCachedCharacters = 65536;
    private readonly Lock _gate = new();
    private readonly FontCollection _fonts = FontCollection.Shared;
    private readonly Dictionary<LayoutKey, ShapedParagraph<FontEntry>?> _layouts = [];
    private readonly ConditionalWeakTable<TextLayout, InstanceLayout> _largeLayouts = new();
    private readonly Queue<LayoutKey> _order = [];
    private readonly Dictionary<FontEntry, HarfBuzzSharp.Font> _shapers = [];
    private readonly GlyphMaskCache _coverage = new();
    private readonly GlyphLruCache<(FontEntry Face, ushort Glyph, float Size), Rect> _inkBounds = new(4096, 4096 * 16);
    private int _cachedCharacters;
    private int _fontGeneration = -1;
    private IReadOnlyList<string>? _defaultFallbacks;
    private string? _fallbackLocale;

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

    internal RasterizedGlyph? Rasterize(FontEntry face, ushort index, float physicalSize, float subpixelX = 0,
        byte? gammaBucket = null) => _coverage.Get(face, index, physicalSize, subpixelX, gammaBucket);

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
                layout.Font.Style, layout.Font.UseLiteralFamily, layout.Font.FallbackFamilies.Count == 0
                    ? string.Empty : string.Join('\0', layout.Font.FallbackFamilies),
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
                ? ShapedParagraph<FontEntry>.Shape(layout, this, metrics, blendText) : null;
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
        var locale = FontCollection.FallbackLocale;
        if (generation == _fontGeneration && ReferenceEquals(fallbacks, _defaultFallbacks) && locale == _fallbackLocale) return;
        _layouts.Clear();
        _largeLayouts.Clear();
        _order.Clear();
        _cachedCharacters = 0;
        _coverage.Clear();
        _inkBounds.Clear();
        foreach (var shaper in _shapers.Values) shaper.Dispose();
        _shapers.Clear();
        _fontGeneration = generation;
        _defaultFallbacks = fallbacks;
        _fallbackLocale = locale;
    }

    public bool TryGetFontMetrics(Font font, out FontMetrics metrics)
    {
        var primary = ResolvePrimary(font);
        if (primary?.AcquireFontInfo() is { } info)
        {
            metrics = info.GetMetrics(Math.Max(1, font.Size), blendText);
            return true;
        }
        metrics = default;
        return false;
    }

    public bool TryGetGlyphMetrics(Font font, Rune rune, out GlyphMetrics metrics)
    {
        if (blendText)
        {
            lock (_gate)
            {
                EnsureFontsCurrent();
                var face = ((IShapingFontSource<FontEntry>)this).ResolveTypeface(font, rune.ToString());
                if (face?.AcquireFontInfo() is { } info)
                {
                    var glyph = info.GetGlyph(rune.Value);
                    var size = Math.Max(1, font.Size);
                    metrics = new GlyphMetrics(info.GetAdvance(glyph, size), info.GetBounds(glyph, size));
                    return true;
                }
            }
        }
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
            if (info.GetGlyph(rune.Value) == 0) return false;
        }
        return true;
    }

    HarfBuzzSharp.Font? IShapingFontSource<FontEntry>.GetShaper(FontEntry face)
    {
        if (_shapers.TryGetValue(face, out var existing)) return existing;
        if (face.AcquireFontInfo() is not { } info) return null;
        var shaper = info.CreateFont(blendText ? info.UnitsPerEm : ShapedParagraph<FontEntry>.ShapingScale);
        if (_shapers.Count >= 32)
        {
            foreach (var old in _shapers.Values) old.Dispose();
            _shapers.Clear();
        }
        _shapers.Add(face, shaper);
        return shaper;
    }

    bool IShapingFontSource<FontEntry>.HasColorGlyphs(FontEntry face) => face.AcquireFontInfo()?.HasColorGlyphs == true;

    void IShapingFontSource<FontEntry>.GetGlyphBounds(FontEntry face, float size, ReadOnlySpan<ushort> glyphs,
        Span<Rect> bounds)
    {
        var info = face.AcquireFontInfo()!;
        size = Math.Max(1, size);
        for (var i = 0; i < glyphs.Length; i++)
        {
            var key = (face, glyphs[i], size);
            if (!_inkBounds.TryGet(key, out var ink))
            {
                ink = blendText ? info.GetBounds(glyphs[i], size) : info.GetLayoutInkBounds(glyphs[i], size);
                _inkBounds.Add(key, ink, 16);
            }
            bounds[i] = ink;
        }
    }

    private readonly record struct LayoutKey(string Text, string Family, float Size, FontWeight Weight, FontStyle Style,
        bool LiteralFamily, string Fallbacks, float Width, TextAlignment Alignment, BidiDirection Direction,
        BidiTextMode Bidi, float LineHeight, TextWrappingOptions Options);

    private sealed record InstanceLayout(LayoutKey Key, ShapedParagraph<FontEntry>? Paragraph);
}
