using System.Buffers.Binary;
using Square.Graphics;

namespace Square.Text.Glyph;

internal sealed class OpenTypeFace
{
    private readonly HarfBuzzSharp.Font _font;
    private readonly ReadOnlyMemory<byte> _data;
    private readonly Lazy<TrueTypeGridFitter?> _gridFitter;
    internal Lazy<BlendOpenTypeLayout> BlendLayout { get; }
    private readonly int _ascent;
    private readonly int _descent;
    private readonly int _lineGap;
    private readonly (int Ascent, int Descent, int Gap) _blendMetrics;

    private OpenTypeFace(HarfBuzzSharp.Face face, ReadOnlyMemory<byte> data, int offset)
    {
        Face = face;
        _data = data;
        UnitsPerEm = face.UnitsPerEm;
        GlyphCount = face.GlyphCount;
        _font = CreateFont(UnitsPerEm);
        _gridFitter = new(() => TrueTypeGridFitter.Create(data, offset));
        BlendLayout = new(() => new BlendOpenTypeLayout(data, offset));
        BitmapStrikeCacheKey = face.HasColorPng ? new object() : null;
        HasColorGlyphs = BitmapStrikeCacheKey != null || face.HasPalettes || face.HasColorSvg;

        // Horizontal layout uses the face's hhea metrics, including its original line gap.
        using var hhea = face.ReferenceTable(new HarfBuzzSharp.Tag('h', 'h', 'e', 'a'));
        var table = hhea.AsSpan();
        _ascent = BinaryPrimitives.ReadInt16BigEndian(table[4..]);
        _descent = BinaryPrimitives.ReadInt16BigEndian(table[6..]);
        _lineGap = BinaryPrimitives.ReadInt16BigEndian(table[8..]);
        using var os2 = face.ReferenceTable(new HarfBuzzSharp.Tag('O', 'S', '/', '2'));
        var os = os2.AsSpan();
        _blendMetrics = os.Length >= 78 && (BinaryPrimitives.ReadUInt16BigEndian(os[62..]) & 0x80) != 0
            ? (BinaryPrimitives.ReadInt16BigEndian(os[68..]), Math.Abs((int)BinaryPrimitives.ReadInt16BigEndian(os[70..])),
                BinaryPrimitives.ReadInt16BigEndian(os[72..]))
            : (_ascent, Math.Abs(_descent), _lineGap);
    }

    private HarfBuzzSharp.Face Face { get; }
    internal int UnitsPerEm { get; }
    internal bool HasColorGlyphs { get; }
    // A cached PNG strike should not keep the entire font file or its native face alive.
    internal object? BitmapStrikeCacheKey { get; }
    internal int GlyphCount { get; }

    internal static OpenTypeFace? Load(ReadOnlyMemory<byte> bytes, int index)
    {
        var offset = GetFaceOffset(bytes.Span, index);
        if (offset < 0) return null;
        using var blob = ShareFontBytes(bytes);
        var face = new RetainedFace(blob, index);
        using var head = face.ReferenceTable(new HarfBuzzSharp.Tag('h', 'e', 'a', 'd'));
        using var hhea = face.ReferenceTable(new HarfBuzzSharp.Tag('h', 'h', 'e', 'a'));
        using var cmap = face.ReferenceTable(new HarfBuzzSharp.Tag('c', 'm', 'a', 'p'));
        if (head.Length >= 54 && hhea.Length >= 36 && cmap.Length >= 4 && face.GlyphCount > 0 && face.UnitsPerEm > 0)
        {
            face.MakeImmutable();
            return new OpenTypeFace(face, bytes, offset);
        }
        face.Dispose();
        return null;
    }

    private static unsafe HarfBuzzSharp.Blob ShareFontBytes(ReadOnlyMemory<byte> bytes)
    {
        // The grid fitter and HarfBuzz read the same immutable snapshot. Native shapers can outlive this face.
        var pin = bytes.Pin();
        try
        {
            return new HarfBuzzSharp.Blob((nint)pin.Pointer, bytes.Length, HarfBuzzSharp.MemoryMode.ReadOnly, () => pin.Dispose());
        }
        catch
        {
            pin.Dispose();
            throw;
        }
    }

    internal byte[] CopyFontData()
    {
        var copy = _data.ToArray();
        GC.KeepAlive(this);
        return copy;
    }

    // HarfBuzzSharp 14 releases the native reference only on Dispose(true). Layouts and caches
    // share these objects, so their final release can also be triggered by garbage collection.
    private sealed class RetainedFace(HarfBuzzSharp.Blob blob, int index) : HarfBuzzSharp.Face(blob, index)
    {
        protected override void Dispose(bool disposing) => base.Dispose(true);
    }

    private sealed class RetainedFont(HarfBuzzSharp.Face face) : HarfBuzzSharp.Font(face)
    {
        protected override void Dispose(bool disposing) => base.Dispose(true);
    }

    internal HarfBuzzSharp.Font CreateFont(int scale)
    {
        var font = new RetainedFont(Face);
        font.SetScale(scale, scale);
        font.SetFunctionsOpenType();
        return font;
    }

    internal ushort GetGlyph(int codePoint) => _font.TryGetNominalGlyph((uint)codePoint, out var glyph)
        ? (ushort)glyph : (ushort)0;

    internal float GetAdvance(ushort index, float size) => _font.GetHorizontalGlyphAdvance(index) * (size / UnitsPerEm);

    internal float GetMaskAdvance(ushort index, float size) => _gridFitter.Value is { } reader
        ? reader.GetAdvance(index) * (size / UnitsPerEm) : GetAdvance(index, size);

    internal Rect GetBounds(ushort index, float size)
    {
        if (!_font.TryGetGlyphExtents(index, out var bounds)) return default;
        var scale = size / UnitsPerEm;
        return new Rect(bounds.XBearing * scale, -bounds.YBearing * scale, bounds.Width * scale, -bounds.Height * scale);
    }

    internal Rect GetLayoutInkBounds(ushort index, float size)
    {
        if (size is > 0 and <= GlyphScanConverter.MaxDimension && _gridFitter.Value != null)
        {
            // Use the same fitted outline and pixel box as paint, without allocating a bitmap during layout.
            var outline = new GlyphOutline(1, 0);
            if (TryDrawGridFittedGlyph(index, size, outline) &&
                GlyphScanConverter.GetPixelBounds(outline.Edges) is { IsEmpty: false } ink) return ink;
        }
        return GetBounds(index, size);
    }

    internal FontMetrics GetMetrics(float size, bool blendText = false)
    {
        var scale = size / UnitsPerEm;
        var ascent = -(blendText ? _blendMetrics.Ascent : _ascent) * scale;
        var descent = (blendText ? _blendMetrics.Descent : -_descent) * scale;
        return new FontMetrics(ascent, ascent, descent, descent, (blendText ? _blendMetrics.Gap : _lineGap) * scale);
    }

    internal void DrawGlyph(ushort index, GlyphOutlineSink outline) => HarfBuzzGlyphOutline.Draw(_font, index, outline);

    internal void DrawUnhintedMaskOutline(ushort index, GlyphOutline outline)
    {
        if (_gridFitter.Value?.TryDrawUnhinted(index, outline) != true) DrawGlyph(index, outline);
        GC.KeepAlive(this);
    }

    internal bool TryDrawGridFittedGlyph(ushort index, float size, GlyphOutline outline, bool monochrome = false)
    {
        var drawn = _gridFitter.Value?.TryDraw(index, size, UnitsPerEm, outline, monochrome) == true;
        GC.KeepAlive(this); // Grid fitting can hold spans into the mapped file across GC safepoints.
        return drawn;
    }

    // TTC offsets are relative to the entire file. A single SFNT starts at zero.
    internal static int GetFaceOffset(ReadOnlySpan<byte> data, int index)
    {
        if (data.Length < 12 || index < 0) return -1;
        var offset = 0;
        if (data[..4].SequenceEqual("ttcf"u8))
        {
            var count = BinaryPrimitives.ReadUInt32BigEndian(data[8..]);
            if ((uint)index >= count || count > (data.Length - 12) / 4) return -1;
            var entry = BinaryPrimitives.ReadUInt32BigEndian(data[(12 + index * 4)..]);
            if (entry > data.Length - 12) return -1;
            offset = (int)entry;
        }
        else if (index != 0) return -1;

        var directory = data[offset..];
        var signature = BinaryPrimitives.ReadUInt32BigEndian(directory);
        if (signature is not (0x00010000 or 0x4F54544F or 0x74727565 or 0x74797031)) return -1;
        var tables = BinaryPrimitives.ReadUInt16BigEndian(directory[4..]);
        return tables > 0 && tables <= (directory.Length - 12) / 16 ? offset : -1;
    }
}
