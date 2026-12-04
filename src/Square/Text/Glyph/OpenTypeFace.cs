using System.Buffers.Binary;
using Square.Graphics;

namespace Square.Text.Glyph;

internal sealed class OpenTypeFace
{
    private readonly HarfBuzzSharp.Font _font;
    private readonly Lazy<TrueTypeGridFitter?> _gridFitter;
    private readonly int _ascent;
    private readonly int _descent;
    private readonly int _lineGap;

    private OpenTypeFace(HarfBuzzSharp.Face face, byte[] data, int offset)
    {
        Face = face;
        UnitsPerEm = face.UnitsPerEm;
        _font = CreateFont(UnitsPerEm);
        _gridFitter = new(() => TrueTypeGridFitter.Create(data, offset));
        BitmapStrikeCacheKey = face.HasColorPng ? new object() : null;
        HasColorGlyphs = BitmapStrikeCacheKey != null || face.HasPalettes || face.HasColorSvg;

        // Horizontal layout uses the face's hhea metrics, including its original line gap.
        using var hhea = face.ReferenceTable(new HarfBuzzSharp.Tag('h', 'h', 'e', 'a'));
        var table = hhea.AsSpan();
        _ascent = BinaryPrimitives.ReadInt16BigEndian(table[4..]);
        _descent = BinaryPrimitives.ReadInt16BigEndian(table[6..]);
        _lineGap = BinaryPrimitives.ReadInt16BigEndian(table[8..]);
    }

    private HarfBuzzSharp.Face Face { get; }
    internal int UnitsPerEm { get; }
    internal bool HasColorGlyphs { get; }
    // A cached PNG strike should not keep the entire font file or its native face alive.
    internal object? BitmapStrikeCacheKey { get; }
    internal int GlyphCount => Face.GlyphCount;

    internal static unsafe OpenTypeFace? Load(byte[] bytes, int index)
    {
        var offset = GetFaceOffset(bytes, index);
        if (offset < 0) return null;
        fixed (byte* data = bytes)
        {
            using var blob = new HarfBuzzSharp.Blob((nint)data, bytes.Length, HarfBuzzSharp.MemoryMode.Duplicate);
            var face = new HarfBuzzSharp.Face(blob, index);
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
    }

    internal HarfBuzzSharp.Font CreateFont(int scale)
    {
        var font = new HarfBuzzSharp.Font(Face);
        font.SetScale(scale, scale);
        font.SetFunctionsOpenType();
        return font;
    }

    internal ushort GetGlyph(int codePoint) => _font.TryGetNominalGlyph((uint)codePoint, out var glyph)
        ? (ushort)glyph : (ushort)0;

    internal float GetAdvance(ushort index, float size) => _font.GetHorizontalGlyphAdvance(index) * (size / UnitsPerEm);

    internal Rect GetBounds(ushort index, float size)
    {
        if (!_font.TryGetGlyphExtents(index, out var bounds)) return default;
        var scale = size / UnitsPerEm;
        return new Rect(bounds.XBearing * scale, -bounds.YBearing * scale, bounds.Width * scale, -bounds.Height * scale);
    }

    internal FontMetrics GetMetrics(float size)
    {
        var scale = size / UnitsPerEm;
        var ascent = -_ascent * scale;
        var descent = -_descent * scale;
        return new FontMetrics(ascent, ascent, descent, descent, _lineGap * scale);
    }

    internal void DrawGlyph(ushort index, GlyphOutline outline) => HarfBuzzGlyphOutline.Draw(_font, index, outline);

    internal bool TryDrawGridFittedGlyph(ushort index, float size, GlyphOutline outline) =>
        _gridFitter.Value?.TryDraw(index, size, UnitsPerEm, outline) == true;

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
