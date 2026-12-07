using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;
using Square.Graphics;
using Square.Graphics.Codecs;
using Square.Text.Fonts;
using Square.Text.Glyph;
using Xunit;

namespace Square.Backends.Tests;

public sealed class BitmapGlyphTests
{
    [Fact]
    public void ShaperSharesTheFontBytesAndReleasesThemWithItsLastNativeReference()
    {
        var (shaper, bytes) = CreateShaper();
        using (shaper)
        {
            Collect();
            Assert.True(bytes.IsAlive);
            Assert.True(shaper.TryGetNominalGlyph(0x1f600, out var glyph));
            Assert.Equal(2u, glyph);
        }
        Collect();
        Assert.False(bytes.IsAlive);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (HarfBuzzSharp.Font, WeakReference) CreateShaper()
        {
            var data = MakeFont();
            var face = Assert.IsType<OpenTypeFace>(OpenTypeFace.Load(data, 0));
            return (face.CreateFont(16), new WeakReference(data));
        }

    }

    [Fact]
    public void MappedFontSurvivesFileReplacementAndIsReleasedWithTheLastShaper()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("square-mapped-font-");
        var path = Path.Combine(directory.FullName, "face.ttf");
        var original = Path.Combine(directory.FullName, "original.ttf");
        try
        {
            using (var shaper = ReplaceFileAndKeepShaper(path, original))
            {
                Collect();
                Assert.True(shaper.TryGetNominalGlyph(0x1f600, out var glyph));
                Assert.Equal(2u, glyph);
                Assert.Throws<IOException>(() => File.OpenWrite(original).Dispose());
            }
            Collect();
            using var exclusive = File.Open(original, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally { directory.Delete(recursive: true); }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static HarfBuzzSharp.Font ReplaceFileAndKeepShaper(string path, string original)
        {
            var bytes = MakeFont();
            File.WriteAllBytes(path, bytes);
            var entry = new FontEntry("File-backed font", path);
            var face = Assert.IsType<OpenTypeFace>(entry.AcquireFontInfo());
            File.Move(path, original);
            File.WriteAllBytes(path, [1, 2, 3]);
            Assert.Equal(bytes, entry.GetData());
            return face.CreateFont(16);
        }
    }

    private static void Collect()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    [Fact]
    public void ForegroundChangesReuseTheRawMaskAndKeepItsCoverageIntact()
    {
        var entry = new FontEntry("Bitmap masks", MakeFont());
        var cache = new GlyphMaskCache();
        var dark = Assert.IsType<RasterizedGlyph>(cache.Get(entry, 2, 16, 0, 0));
        var raw = Assert.IsType<RasterizedGlyph>(cache.Get(entry, 2, 16, 0, null));
        var light = Assert.IsType<RasterizedGlyph>(cache.Get(entry, 2, 16, 0, 7));
        Assert.Equal(new byte[] { 0, 91, 0, 0 }, dark.Coverage);
        Assert.Equal(new byte[] { 0, 188, 0, 0 }, light.Coverage);
        Assert.Equal(new byte[] { 0, 128, 0, 0 }, raw.Coverage);
        Assert.Same(raw, cache.Get(entry, 2, 16, 0, null));
        Assert.Same(dark, cache.Get(entry, 2, 16, 0, 0));
    }

    [Fact]
    public void DeviceSizeSelectsBothTheBitmapStrikeAndItsBearings()
    {
        var entry = new FontEntry("Bitmap glyphs", MakeFont());
        var small = Assert.IsType<RasterizedGlyph>(ManagedGlyphRasterizer.RasterizeGlyph(entry, 8, 2, 0.25f));
        Assert.Equal((3, 1, -1, -2, 8f), (small.Width, small.Height, small.OffsetX, small.OffsetY, small.AdvanceX));
        Assert.Equal(new byte[] { 191, 64, 0, 0 }, small.Coverage);

        var large = Assert.IsType<RasterizedGlyph>(ManagedGlyphRasterizer.RasterizeGlyph(entry, 16, 2, 0));
        Assert.Equal((2, 1, 1, 0, 16f), (large.Width, large.Height, large.OffsetX, large.OffsetY, large.AdvanceX));
        Assert.Equal(new byte[] { 0, 128, 0, 0 }, large.Coverage);

        var scaled = Assert.IsType<RasterizedGlyph>(ManagedGlyphRasterizer.RasterizeGlyph(entry, 4, 2, 0));
        Assert.Equal((2, 1, -1, -1), (scaled.Width, scaled.Height, scaled.OffsetX, scaled.OffsetY));
        Assert.Equal(new byte[] { 64, 0, 0, 0 }, scaled.Coverage);
    }

    [Fact]
    public async Task RegisteredBitmapGlyphsRenderByRuneAndSpaceRetainsItsAdvance()
    {
        var face = new FontFace("Square bitmap glyph fixture", MakeFont());
        await face.LoadAsync();
        var rasterizer = new SystemGlyphRasterizer();
        var font = new Font(face.Family, 16);
        foreach (var rune in "❤😀".EnumerateRunes())
        {
            var glyph = Assert.IsType<RasterizedGlyph>(rasterizer.Rasterize(font, rune));
            Assert.Equal(new byte[] { 0, 128, 0, 0 }, glyph.Coverage);
        }
        var space = Assert.IsType<RasterizedGlyph>(rasterizer.Rasterize(font, ' '));
        Assert.Empty(space.Coverage);
        Assert.Equal(8f, space.AdvanceX);
    }

    [Fact]
    public async Task UnreadableArtworkAllowsFallback()
    {
        var broken = new FontFace("Square damaged bitmap fixture", MakeFont(corrupt: true));
        var fallback = new FontFace("Square fallback bitmap fixture", MakeFont());
        await broken.LoadAsync();
        await fallback.LoadAsync();
        var font = new Font(broken.Family, 16) { FallbackFamilies = [fallback.Family] };
        var glyph = Assert.IsType<RasterizedGlyph>(new SystemGlyphRasterizer().Rasterize(font, '❤'));
        Assert.Equal(new byte[] { 0, 128, 0, 0 }, glyph.Coverage);
    }

    // Three glyph IDs: .notdef, space, and one bitmap shared by a BMP and a supplementary code point.
    private static byte[] MakeFont(bool corrupt = false)
    {
        var head = new byte[54];
        Write32(head, 0, 0x10000);
        Write32(head, 12, 0x5f0f3cf5);
        Write16(head, 18, 1024);
        var hhea = new byte[36];
        Write32(hhea, 0, 0x10000);
        Write16(hhea, 4, 768);
        Write16(hhea, 6, -256);
        Write16(hhea, 34, 3);
        var metrics = new byte[12];
        Write16(metrics, 4, 512);
        Write16(metrics, 8, 1024);
        byte[] maxp = [0, 0, 0x50, 0, 0, 3];

        var cmap = new byte[64];
        Write16(cmap, 2, 1);
        Write16(cmap, 4, 3);
        Write16(cmap, 6, 10);
        Write32(cmap, 8, 12);
        Write16(cmap, 12, 12);
        Write32(cmap, 16, 52);
        Write32(cmap, 24, 3);
        var group = 28;
        foreach (var (codePoint, glyph) in new[] { (0x20, 1), (0x2764, 2), (0x1f600, 2) })
        {
            Write32(cmap, group, codePoint);
            Write32(cmap, group + 4, codePoint);
            Write32(cmap, group + 8, glyph);
            group += 12;
        }

        var small = MakeStrike(8, -1, 1, 255, 0, corrupt);
        var large = MakeStrike(16, 1, -1, 0, 128, corrupt);
        var sbix = new byte[16 + small.Length + large.Length];
        Write16(sbix, 0, 1);
        Write16(sbix, 2, 1);
        Write32(sbix, 4, 2);
        Write32(sbix, 8, 16);
        Write32(sbix, 12, 16 + small.Length);
        small.CopyTo(sbix, 16);
        large.CopyTo(sbix, 16 + small.Length);
        return TestFontTables.Build(("head", head), ("hhea", hhea), ("hmtx", metrics), ("cmap", cmap), ("maxp", maxp), ("sbix", sbix));
    }

    private static byte[] MakeStrike(int ppem, int left, int bottom, byte firstAlpha, byte secondAlpha, bool corrupt)
    {
        using var bitmap = new Bitmap(2, 1);
        bitmap.GetPixel(0, 0)[3] = firstAlpha;
        bitmap.GetPixel(1, 0)[3] = secondAlpha;
        using var png = new MemoryStream();
        BitmapPngEncoder.Save(bitmap, png);
        var strike = new byte[28 + png.Length];
        Write16(strike, 0, ppem);
        Write16(strike, 2, 72);
        for (var i = 0; i < 3; i++) Write32(strike, 4 + 4 * i, 20);
        Write32(strike, 16, strike.Length);
        Write16(strike, 20, left);
        Write16(strike, 22, bottom);
        "png "u8.CopyTo(strike.AsSpan(24));
        png.ToArray().CopyTo(strike, 28);
        if (corrupt) strike[^1] ^= 1; // invalid IEND CRC, but valid dimensions
        return strike;
    }

    private static void Write16(byte[] data, int offset, int value) =>
        BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(offset), (short)value);

    private static void Write32(byte[] data, int offset, int value) =>
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(offset), value);
}
