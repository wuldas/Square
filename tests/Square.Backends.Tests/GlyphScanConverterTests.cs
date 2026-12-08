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
        var outline = new GlyphOutline(1, 0.25f) { SymmetricSmoothing = false };
        outline.MoveTo(0, -0.25f);
        outline.LineTo(1, -0.25f);
        outline.LineTo(1, -1.25f);
        outline.LineTo(0, -1.25f);
        outline.Close();

        var natural = Assert.IsType<RasterizedGlyph>(GlyphScanConverter.Rasterize(outline, 2));
        var symmetric = Assert.IsType<RasterizedGlyph>(GlyphScanConverter.Rasterize(outline.Edges, 2));
        Assert.Equal(new byte[] { 191, 64, 0, 0, 0, 0, 0, 0 }, natural.Coverage);
        Assert.Equal(new byte[] { 143, 48, 0, 0, 48, 16, 0, 0 }, symmetric.Coverage);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(0.25f)]
    [InlineData(0.5f)]
    [InlineData(0.75f)]
    public void NaturalThinDiagonalsStayConnectedWithoutExceedingOneRowOfInk(float phase)
    {
        foreach (var reverse in new[] { false, true })
        {
            var outline = new GlyphOutline(1, phase) { SymmetricSmoothing = false };
            var left = reverse ? -1.625f : -2.625f;
            var right = reverse ? -2.625f : -1.625f;
            outline.MoveTo(-2, -left);
            outline.LineTo(6, -right);
            outline.LineTo(6, -(right + 0.25f));
            outline.LineTo(-2, -(left + 0.25f));
            outline.Close();

            var glyph = Assert.IsType<RasterizedGlyph>(GlyphScanConverter.Rasterize(outline, 8));
            Assert.Equal(-3, glyph.OffsetY);
            Assert.Equal(2, glyph.Height);
            for (var i = 0; i < glyph.Width; i++)
            {
                var x = glyph.OffsetX + i;
                var span = Math.Min(x + 1, 6 + phase) - Math.Max(x, -2 + phase);
                var ink = glyph.Coverage[i] + glyph.Coverage[glyph.Stride + i];
                Assert.InRange(ink, (int)MathF.Floor(span * 0.25f * 255) - 1, (int)MathF.Ceiling(span * 255) + 1);
                if (x == 2) Assert.InRange(ink, 63, 65); // Entirely between centers: retain the quarter-pixel stroke weight.
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NaturalHairlineWithNoCenterHitsDepositsItsAreaInOneRow(bool sharedEdge)
    {
        var outline = new GlyphOutline(1, 0.25f) { SymmetricSmoothing = false };
        if (sharedEdge)
        {
            AddBox(outline, 0, 0.875f, 2, 1);
            AddBox(outline, 0, 1, 2, 1.125f);
        }
        else AddBox(outline, 0, 0.875f, 2, 1.125f);
        var mask = Assert.IsType<RasterizedGlyph>(GlyphScanConverter.Rasterize(outline, 2));
        Assert.Equal(new byte[] { 0, 0, 0, 0, 48, 64, 16, 0 }, mask.Coverage);
    }

    [Fact]
    public void NaturalDropoutRespectsResolvedStemsCountersAndCancelledContours()
    {
        var outline = new GlyphOutline(1, 0) { SymmetricSmoothing = false };
        AddBox(outline, 0, 0, 4, 4);
        AddBox(outline, 1, 1, 3, 3, reverse: true);
        AddBox(outline, 0, 4.1f, 4, 4.2f); // between centers; row 3 already carries the enclosing stroke
        AddBox(outline, 4, 1.9f, 6, 2.1f);
        AddBox(outline, 4, 1.9f, 6, 2.1f, reverse: true);
        var glyph = Assert.IsType<RasterizedGlyph>(GlyphScanConverter.Rasterize(outline, 6));
        for (var y = 0; y < glyph.Height; y++)
        for (var x = 0; x < glyph.Width; x++)
        {
            var onBox = x < 4 && y < 4 && (x == 0 || x == 3 || y == 0 || y == 3);
            Assert.Equal(onBox ? 255 : 0, glyph.Coverage[y * glyph.Stride + x]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NearlyFlatTerminalHookStaysConnectedOnTheInsideBoundaryRow(bool mirror)
    {
        var outline = new GlyphOutline(1, 0.25f) { SymmetricSmoothing = false };
        var sign = mirror ? 1 : -1;
        outline.MoveTo(3, 0);
        outline.LineTo(4, 0);
        outline.LineTo(4, sign * (3 + 1f / 256));
        outline.LineTo(0, sign * (3 + 1f / 256));
        outline.LineTo(0, sign * (3 - 1f / 32));
        outline.LineTo(3, sign * (3 - 1f / 64));
        outline.Close();

        var glyph = Assert.IsType<RasterizedGlyph>(GlyphScanConverter.Rasterize(outline, 5));
        var hookRow = (mirror ? -3 : 2) - glyph.OffsetY;
        var outside = (mirror ? -4 : 3) - glyph.OffsetY;
        Assert.Equal(new byte[] { 191, 255, 255, 255, 64 }, glyph.Coverage.AsSpan(hookRow * glyph.Stride, glyph.Width).ToArray());
        Assert.DoesNotContain(glyph.Coverage.AsSpan(outside * glyph.Stride, glyph.Width).ToArray(), pixel => pixel != 0);
    }

    [Fact]
    public void NaturalSpanIncludesBothCentersOnItsOutline()
    {
        var outline = new GlyphOutline(1, 0) { SymmetricSmoothing = false };
        AddBox(outline, 0, 0.5f, 1, 1.5f);
        var mask = Assert.IsType<RasterizedGlyph>(GlyphScanConverter.Rasterize(outline, 1));
        Assert.Equal(new byte[] { 255, 0, 0, 0, 255, 0, 0, 0 }, mask.Coverage);
    }

    private static void AddBox(GlyphOutline outline, float left, float top, float right, float bottom, bool reverse = false)
    {
        outline.MoveTo(left, -top);
        outline.LineTo(reverse ? left : right, -(reverse ? bottom : top));
        outline.LineTo(right, -bottom);
        outline.LineTo(reverse ? right : left, -(reverse ? top : bottom));
        outline.Close();
    }

    [Fact]
    public void MonochromeRecoversMissedThinStemsAtSinglePixelWidthInBothAxes()
    {
        var verticalEdges = new List<GlyphOutline.Edge>();
        var outline = new GlyphOutline(1, 0, verticalEdges: verticalEdges);
        AddBox(0, 0.9f, 4, 1.1f);
        AddBox(5.9f, 0, 6.1f, 4);
        var glyph = Assert.IsType<RasterizedGlyph>(GlyphScanConverter.RasterizeMonochrome(outline.Edges, verticalEdges, 7));
        Assert.Equal((7, 4, 0, 0), (glyph.Width, glyph.Height, glyph.OffsetX, glyph.OffsetY));
        for (var y = 0; y < glyph.Height; y++)
        for (var x = 0; x < glyph.Width; x++)
            Assert.Equal(x == 6 || (y == 1 && x < 4) ? 255 : 0, glyph.Coverage[y * glyph.Stride + x]);

        void AddBox(float left, float top, float right, float bottom)
        {
            outline.MoveTo(left, -top);
            outline.LineTo(right, -top);
            outline.LineTo(right, -bottom);
            outline.LineTo(left, -bottom);
            outline.Close();
        }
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
