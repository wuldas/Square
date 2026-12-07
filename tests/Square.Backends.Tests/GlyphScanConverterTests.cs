using Square.Text.Glyph;
using Xunit;

namespace Square.Backends.Tests;

public sealed class GlyphScanConverterTests
{
    [Fact]
    public void FractionalTriangleIntegratesCoverageAtPixelBoundaries()
    {
        var outline = new GlyphOutline(1, 0.25f);
        outline.MoveTo(0, 0);
        outline.LineTo(1, 0);
        outline.LineTo(0, -1);
        outline.Close();

        var glyph = Assert.IsType<RasterizedGlyph>(GlyphScanConverter.Rasterize(outline.Edges, 3));
        Assert.Equal((2, 1, 4, 0, 0), (glyph.Width, glyph.Height, glyph.Stride, glyph.OffsetX, glyph.OffsetY));
        Assert.Equal(new byte[] { 120, 8, 0, 0 }, glyph.Coverage);
        Assert.Equal(3, glyph.AdvanceX);
    }

    [Fact]
    public void AsymmetricSmoothingKeepsHorizontalCoverageOnThePixelCenterScanline()
    {
        var outline = new GlyphOutline(1, 0.25f);
        outline.MoveTo(0, -0.25f);
        outline.LineTo(1, -0.25f);
        outline.LineTo(1, -1.25f);
        outline.LineTo(0, -1.25f);
        outline.Close();

        var natural = Assert.IsType<RasterizedGlyph>(GlyphScanConverter.Rasterize(outline.Edges, 2, symmetricSmoothing: false));
        var symmetric = Assert.IsType<RasterizedGlyph>(GlyphScanConverter.Rasterize(outline.Edges, 2, symmetricSmoothing: true));
        Assert.Equal(new byte[] { 191, 64, 0, 0, 0, 0, 0, 0 }, natural.Coverage);
        Assert.Equal(new byte[] { 143, 48, 0, 0, 48, 16, 0, 0 }, symmetric.Coverage);
    }

    [Fact]
    public void OppositeContourCutsAHoleAndOverlappingContoursUseNonzeroWinding()
    {
        var outline = new GlyphOutline(1, 0);
        AddBox(0, 0, 3, 3, reverse: false);
        AddBox(1, 1, 2, 2, reverse: true);
        AddBox(2, 0, 4, 3, reverse: false);

        var glyph = Assert.IsType<RasterizedGlyph>(GlyphScanConverter.Rasterize(outline.Edges, 0));
        Assert.Equal(new byte[] { 255, 255, 255, 255, 255, 0, 255, 255, 255, 255, 255, 255 }, glyph.Coverage);

        void AddBox(float left, float top, float right, float bottom, bool reverse)
        {
            outline.MoveTo(left, -top);
            outline.LineTo(reverse ? left : right, -(reverse ? bottom : top));
            outline.LineTo(right, -bottom);
            outline.LineTo(reverse ? right : left, -(reverse ? top : bottom));
            outline.Close();
        }
    }

    [Fact]
    public void SelfIntersectionSplitsTheScanBandBeforeIntegrating()
    {
        var outline = new GlyphOutline(1, 0);
        outline.MoveTo(0, 0);
        outline.LineTo(1, -1);
        outline.LineTo(0, -1);
        outline.LineTo(1, 0);
        outline.Close();

        var glyph = Assert.IsType<RasterizedGlyph>(GlyphScanConverter.Rasterize(outline.Edges, 0));
        Assert.Equal(new byte[] { 128, 0, 0, 0 }, glyph.Coverage);
    }

    [Fact]
    public void IntersectionAndShortContourInTheSameRowIntegrateIndependently()
    {
        var outline = new GlyphOutline(1, 0);
        outline.MoveTo(0, 0);
        outline.LineTo(1, -1);
        outline.LineTo(0, -1);
        outline.LineTo(1, 0);
        outline.Close();
        outline.MoveTo(1, -0.25f);
        outline.LineTo(2, -0.25f);
        outline.LineTo(2, -0.75f);
        outline.LineTo(1, -0.75f);
        outline.Close();

        var glyph = Assert.IsType<RasterizedGlyph>(GlyphScanConverter.Rasterize(outline.Edges, 0));
        Assert.Equal(new byte[] { 128, 128, 0, 0 }, glyph.Coverage);
    }
}
