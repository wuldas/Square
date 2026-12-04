using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Square.Graphics;
using Square.Graphics.Codecs;

namespace Square.Text.Glyph;

internal static unsafe partial class HarfBuzzGlyphBitmap
{
    private const string Library = "libHarfBuzzSharp";
    private const int MaxPngBytes = 64 * 1024 * 1024;
    private static readonly PngDecodeOptions PngOptions = new(MaxPngBytes, MaxPngBytes, static (width, height) =>
    {
        if (width > GlyphScanConverter.MaxDimension || height > GlyphScanConverter.MaxDimension)
            throw new InvalidDataException("Embedded glyph bitmap exceeds the supported dimensions.");
    });

    internal static RasterizedGlyph? Rasterize(OpenTypeFace face, ushort index, float size, float subpixelX, float advance)
    {
        // Both the PNG and its bearings depend on the selected sbix/CBDT strike. Set ppem on
        // a private font so that other sizes and HarfBuzz shaping keep their own scale.
        using var font = face.CreateFont(face.UnitsPerEm);
        var ppem = (uint)Math.Max(1, MathF.Floor(size + 0.5f));
        SetPixelsPerEm(font.Handle, ppem, ppem);
        var hasBounds = font.TryGetGlyphExtents(index, out var extents) && extents.Width > 0 && extents.Height < 0;
        var blob = ReferencePng(font.Handle, index);
        try
        {
            var bytes = GetBlobData(blob, out var length);
            if (length == 0) return hasBounds ? null : GlyphScanConverter.EmptyMask(advance);
            if (!hasBounds || bytes == null || length > MaxPngBytes) return null;
            using var bitmap = PngDecoder.Decode(new ReadOnlySpan<byte>(bytes, (int)length), PngOptions);
            var scale = (double)size / face.UnitsPerEm;
            return ScaleMask(bitmap, extents.XBearing * scale + subpixelX, extents.YBearing * -scale,
                extents.Width * scale, extents.Height * -scale, advance);
        }
        catch (InvalidDataException) { return null; }
        finally { DestroyBlob(blob); }
    }

    private static RasterizedGlyph? ScaleMask(Bitmap bitmap, double left, double top, double width, double height, float advance)
    {
        var xMin = Math.Floor(left);
        var yMin = Math.Floor(top);
        var xMax = Math.Ceiling(left + width);
        var yMax = Math.Ceiling(top + height);
        if (xMin < int.MinValue || yMin < int.MinValue || xMax > int.MaxValue || yMax > int.MaxValue ||
            xMax - xMin > GlyphScanConverter.MaxDimension || yMax - yMin > GlyphScanConverter.MaxDimension) return null;
        var maskWidth = (int)(xMax - xMin);
        var maskHeight = (int)(yMax - yMin);
        var stride = (maskWidth + 3) & ~3;
        var coverage = new byte[stride * maskHeight];
        var scaleX = bitmap.Width / width;
        var scaleY = bitmap.Height / height;
        var sourcePixelArea = 1 / (scaleX * scaleY);

        // Integrate the source alpha over each device pixel. The fractional part outside the
        // strike stays transparent, including at quarter-pixel horizontal pen positions.
        for (var y = 0; y < maskHeight; y++)
        {
            var startY = Math.Max(0, (yMin + y - top) * scaleY);
            var endY = Math.Min(bitmap.Height, (yMin + y + 1 - top) * scaleY);
            for (var x = 0; x < maskWidth; x++)
            {
                var startX = Math.Max(0, (xMin + x - left) * scaleX);
                var endX = Math.Min(bitmap.Width, (xMin + x + 1 - left) * scaleX);
                double alpha = 0;
                for (var sy = (int)startY; sy < endY; sy++)
                {
                    var overlapY = Math.Min(sy + 1, endY) - Math.Max(sy, startY);
                    var row = bitmap.GetRow(sy);
                    for (var sx = (int)startX; sx < endX; sx++)
                    {
                        var overlapX = Math.Min(sx + 1, endX) - Math.Max(sx, startX);
                        alpha += row[sx * 4 + 3] * overlapX * overlapY;
                    }
                }
                coverage[y * stride + x] = (byte)Math.Clamp(alpha * sourcePixelArea + 0.5, 0, 255);
            }
        }
        return new RasterizedGlyph
        {
            Width = maskWidth, Height = maskHeight, Stride = stride, OffsetX = (int)xMin, OffsetY = (int)yMin,
            AdvanceX = advance, Coverage = coverage
        };
    }

    [LibraryImport(Library, EntryPoint = "hb_font_set_ppem")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void SetPixelsPerEm(nint font, uint x, uint y);

    [LibraryImport(Library, EntryPoint = "hb_ot_color_glyph_reference_png")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial nint ReferencePng(nint font, uint glyph);

    [LibraryImport(Library, EntryPoint = "hb_blob_get_data")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial byte* GetBlobData(nint blob, out uint length);

    [LibraryImport(Library, EntryPoint = "hb_blob_destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial void DestroyBlob(nint blob);
}
