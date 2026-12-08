using System.Buffers.Binary;
using Square.Text.Glyph;
using Xunit;

namespace Square.Backends.Tests;

public sealed class TrueTypeGridFitterTests
{
    [Fact]
    public void InstructionsAlignAContourAtTheDeviceSizeAndKeepItsSubpixelPhase()
    {
        // SVTCA[y], PUSHB point 0, MDAP[round], IUP[y].
        var fitter = CreateFitter([0x00, 0xb0, 0x00, 0x2f, 0x30], gridFit: true);
        var outline = new GlyphOutline(1, 0.25f);

        Assert.True(fitter.TryDraw(0, 10, 1000, outline));
        var mask = Assert.IsType<RasterizedGlyph>(GlyphScanConverter.Rasterize(outline.Edges, 3));
        Assert.Equal((3, 2, 0, -3), (mask.Width, mask.Height, mask.OffsetX, mask.OffsetY));
        Assert.Equal(new byte[] { 191, 255, 64, 0, 191, 255, 64, 0 }, mask.Coverage);
        Assert.Equal(3f, mask.AdvanceX);
    }

    [Fact]
    public void GaspCanKeepTheOriginalOutline()
    {
        var fitter = CreateFitter([0x00, 0xb0, 0x00, 0x2f, 0x30], gridFit: false);
        var outline = new GlyphOutline(1, 0);

        Assert.False(fitter.TryDraw(0, 10, 1000, outline));
        Assert.Empty(outline.Edges);
    }

    [Theory]
    [InlineData(31.25f, 31f)]
    [InlineData(31.5f, 32f)]
    public void HeadFlagsDetermineWhetherGridFittingUsesIntegerPpem(float requested, float rounded)
    {
        byte[] align = [0x00, 0xb0, 0, 0x2f, 0x30]; // Round point 0 on Y and interpolate the contour.
        var integer = CreateFitter(align, gridFit: true, headFlags: 8);
        var fractional = CreateFitter(align, gridFit: true);
        var expected = new GlyphOutline(1, 0.25f);
        var snapped = new GlyphOutline(1, 0.25f);
        var unsnapped = new GlyphOutline(1, 0.25f);

        Assert.True(integer.TryDraw(0, rounded, 1000, expected));
        Assert.True(integer.TryDraw(0, requested, 1000, snapped));
        Assert.True(fractional.TryDraw(0, requested, 1000, unsnapped));
        Assert.Equal(expected.Edges, snapped.Edges);
        Assert.False(expected.Edges.SequenceEqual(unsnapped.Edges));
    }

    [Theory]
    [InlineData(5, false, -3)]
    [InlineData(13, true, -4)]
    public void GaspSelectsTheSameSmoothingModeForHintBytecodeAndTheFittedOutline(short flags, bool symmetric, int top)
    {
        // Query GETINFO selector 11, then SCFS sets point 0 at y=2 for symmetric smoothing or y=1 for natural.
        byte[] byMode = [0x00, 0xb0, 0, 0xb8, 8, 0, 0x88, 0x58, 0xb0, 128, 0x1b, 0xb0, 64, 0x59, 0x48, 0x30];
        var fitter = CreateFitter(byMode, gridFit: true, gaspFlags: flags);
        var outline = new GlyphOutline(1, 0);
        Assert.True(fitter.TryDraw(0, 10, 1000, outline));
        Assert.Equal(symmetric, outline.SymmetricSmoothing);
        Assert.Equal(top, GlyphScanConverter.GetPixelBounds(outline.Edges)!.Value.Y);
    }

    [Fact]
    public void UnhintedMaskUsesDesignContoursAndMetricsWhenTheGlyphHasNoProgram()
    {
        var reader = CreateFitter([], gridFit: false);
        var outline = new GlyphOutline(0.01f, 0.25f);
        Assert.True(reader.TryDrawUnhinted(0, outline));
        Assert.Equal(300, reader.GetAdvance(0));
        var raw = Assert.IsType<RasterizedGlyph>(GlyphScanConverter.Rasterize(outline.Edges, 3));
        Assert.Equal((0, -4, 3, 3), (raw.OffsetX, raw.OffsetY, raw.Width, raw.Height));
        Assert.Contains((byte)255, raw.Coverage);
    }

    [Fact]
    public void NaturalRasterizationReceivesTheFinalPointIn26Dot6Precision()
    {
        // The top at 326 design units scales to just under 3.5 px and lands on that row center.
        var fitter = CreateFitter([0x00], gridFit: true);
        var outline = new GlyphOutline(1, 0);
        Assert.True(fitter.TryDraw(0, 10.73f, 1000, outline));
        Assert.Equal(-3.5f, outline.Edges.Min(edge => edge.Top.Y));
        var mask = Assert.IsType<RasterizedGlyph>(GlyphScanConverter.Rasterize(outline, 3));
        Assert.Equal(-4, mask.OffsetY);
        Assert.Equal(255, mask.Coverage[0]);
    }

    [Fact]
    public void MonochromeAndGrayscaleUseSeparateHintProgramsAtTheSameSize()
    {
        // The font sets point 0 to y=2 for ClearType, y=1 for monochrome.
        byte[] byMode = [0x00, 0xb0, 0, 0xb0, 64, 0x88, 0x58, 0xb0, 128, 0x1b, 0xb0, 64, 0x59, 0x48, 0x30];
        var fitter = CreateFitter(byMode, gridFit: true);
        foreach (var monochrome in new[] { false, true, false })
        {
            var outline = new GlyphOutline(1, 0);
            Assert.True(fitter.TryDraw(0, 10, 1000, outline, monochrome));
            Assert.Equal(monochrome ? -3 : -4, GlyphScanConverter.GetPixelBounds(outline.Edges)!.Value.Y);
        }
    }

    [Fact]
    public void OpposingStrokeEdgesMovedOntoTheSameRowUseTheOriginalOutline()
    {
        // SCFS places both sides of an originally two-pixel horizontal stroke at y=1.
        var fitter = CreateFitter([0x00, 0xb1, 0, 64, 0x48, 0xb1, 1, 64, 0x48,
            0xb1, 2, 64, 0x48, 0xb1, 3, 64, 0x48], gridFit: true);
        var outline = new GlyphOutline(1, 0);
        Assert.False(fitter.TryDraw(0, 10, 1000, outline));
        Assert.Empty(outline.Edges);
    }

    [Fact]
    public void CollapsingOneStrokeInACompositeKeepsBothStrokesVisible()
    {
        // Two copies of the same rectangle, four pixels apart. The parent flattens only the first one.
        byte[] collapse = [0x00, 0xb1, 0, 64, 0x48, 0xb1, 1, 64, 0x48,
            0xb1, 2, 64, 0x48, 0xb1, 3, 64, 0x48];
        byte[] composite = [0xff, 0xff, 0, 0, 0, 126, 0, 200, 2, 214,
            0, 0x22, 0, 0, 0, 0, 0x01, 0x03, 0, 0, 0, 0, 1, 144, 0, (byte)collapse.Length, .. collapse];
        var fitter = CreateFitter([0x00, 0xb0, 0, 0x2f, 0x30], gridFit: true, composite);
        var outline = new GlyphOutline(1, 0);

        Assert.True(fitter.TryDraw(1, 10, 1000, outline));
        var mask = Assert.IsType<RasterizedGlyph>(GlyphScanConverter.Rasterize(outline.Edges, 3));
        Assert.Equal((2, 6, -7), (mask.Width, mask.Height, mask.OffsetY));
        Assert.Equal(new byte[] { 255, 255, 0, 0, 255, 255 },
            Enumerable.Range(0, mask.Height).Select(y => mask.Coverage[y * mask.Stride]));
    }

    [Fact]
    public void FittedContoursCanShareAnEdgeWithoutRollingBackTheGlyphProgram()
    {
        // Move the upper edge of the first rectangle and the lower edge of its neighbor to y=4.
        // Both rectangles still have ink. The child's original two-row gap must stay closed.
        byte[] join = [0x00, 0xb9, 0, 2, 1, 0, 0x48, 0xb9, 0, 3, 1, 0, 0x48,
            0xb9, 0, 4, 1, 0, 0x48, 0xb9, 0, 5, 1, 0, 0x48];
        byte[] composite = [0xff, 0xff, 0, 0, 0, 126, 0, 200, 2, 214,
            0, 0x22, 0, 0, 0, 0, 0x01, 0x03, 0, 0, 0, 0, 1, 144, 0, (byte)join.Length, .. join];
        var fitter = CreateFitter([0x00, 0xb0, 0, 0x2f, 0x30], gridFit: true, composite);
        var outline = new GlyphOutline(1, 0);
        Assert.True(fitter.TryDraw(1, 10, 1000, outline));
        var mask = Assert.IsType<RasterizedGlyph>(GlyphScanConverter.Rasterize(outline, 3));
        Assert.Equal((2, 6, -7), (mask.Width, mask.Height, mask.OffsetY));
        for (var y = 0; y < mask.Height; y++) Assert.All(mask.Coverage.AsSpan(y * mask.Stride, 2).ToArray(), p => Assert.Equal(255, p));
    }

    [Fact]
    public void CompositeFitsComponentsBeforePointAttachmentAndParentInstructions()
    {
        // The second component scales by 0.5 and attaches its first point to point 2 of the first component.
        byte[] composite = [0xff, 0xff, 0, 0, 0, 126, 1, 44, 1, 244,
            0, 0x26, 0, 0, 0, 26, 0x01, 0x08, 0, 0, 2, 0, 0x20, 0,
            0, 6, 0x00, 0xb1, 4, 64, 0x38, 0x30]; // SHPIX and IUP[y] move the entire second component up one pixel.
        var fitter = CreateFitter([0x00, 0xb0, 0x00, 0x2f, 0x30], gridFit: true, composite);
        var outline = new GlyphOutline(1, 0);

        Assert.True(fitter.TryDraw(1, 10, 1000, outline));
        var mask = Assert.IsType<RasterizedGlyph>(GlyphScanConverter.Rasterize(outline.Edges, 3));
        Assert.Equal((3, 4, 0, -5), (mask.Width, mask.Height, mask.OffsetX, mask.OffsetY));
        Assert.Equal(new byte[] { 0, 0, 255, 0, 0, 0, 0, 0, 255, 255, 0, 0, 255, 255, 0, 0 }, mask.Coverage);
    }

    [Fact]
    public void JumpLoopFallsBackWithoutChangingTheOutline()
    {
        // PUSHW -3, JMPR returns to the beginning of this instruction stream.
        var fitter = CreateFitter([0xb8, 0xff, 0xfd, 0x1c], gridFit: true);
        var outline = new GlyphOutline(1, 0);

        Assert.False(fitter.TryDraw(0, 10, 1000, outline));
        Assert.Empty(outline.Edges);
    }

    [Fact]
    public void GlyphWritesDoNotLeakIntoTheNextGlyphAtTheSameSize()
    {
        // Read the height from storage, set point 0 and interpolate, then change the stored value.
        byte[] glyph = [0x00, 0xb1, 0, 0, 0x43, 0x48, 0x30, 0xb1, 0, 128, 0x42];
        var fitter = CreateFitter(glyph, gridFit: true, prep: [0xb1, 0, 64, 0x42]);
        var first = new GlyphOutline(1, 0);
        var second = new GlyphOutline(1, 0);

        Assert.True(fitter.TryDraw(0, 10, 1000, first));
        Assert.True(fitter.TryDraw(0, 10, 1000, second));
        Assert.Equal(-3, Assert.IsType<RasterizedGlyph>(GlyphScanConverter.Rasterize(first.Edges, 3)).OffsetY);
        Assert.Equal(first.Edges, second.Edges);
    }

    private static TrueTypeGridFitter CreateFitter(byte[] instructions, bool gridFit, byte[]? composite = null, byte[]? prep = null,
        short headFlags = 0, short? gaspFlags = null)
    {
        var glyphCount = composite == null ? (short)1 : (short)2;
        var head = new byte[54];
        Write(head, 16, headFlags);
        Write(head, 50, 1); // long loca offsets
        var hhea = new byte[36];
        Write(hhea, 4, 800);
        Write(hhea, 6, -200);
        Write(hhea, 34, 1);
        var maxp = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(maxp, 0x00010000);
        Write(maxp, 4, glyphCount);
        Write(maxp, 18, 1); // storage slots
        Write(maxp, 24, 4);
        Write(maxp, 26, (short)instructions.Length);
        var gasp = new byte[8];
        Write(gasp, 0, 1);
        Write(gasp, 2, 1);
        Write(gasp, 4, -1);
        Write(gasp, 6, gaspFlags ?? (gridFit ? (short)5 : (short)0));
        var metrics = new byte[4 + (glyphCount - 1) * 2];
        Write(metrics, 0, 300);

        var glyph = new byte[34 + instructions.Length];
        Write(glyph, 0, 1);
        Write(glyph, 4, 126);
        Write(glyph, 6, 200);
        Write(glyph, 8, 326);
        Write(glyph, 10, 3);
        Write(glyph, 12, (short)instructions.Length);
        instructions.CopyTo(glyph, 14);
        var flags = 14 + instructions.Length;
        glyph.AsSpan(flags, 4).Fill(1); // on-curve points, signed word deltas
        Write(glyph, flags + 6, 200);
        Write(glyph, flags + 10, -200);
        Write(glyph, flags + 12, 126);
        Write(glyph, flags + 16, 200);

        var loca = new byte[(glyphCount + 1) * 4];
        BinaryPrimitives.WriteInt32BigEndian(loca.AsSpan(4), glyph.Length);
        if (composite != null)
        {
            glyph = [.. glyph, .. composite];
            BinaryPrimitives.WriteInt32BigEndian(loca.AsSpan(8), glyph.Length);
        }
        var font = TestFontTables.Build(("head", head), ("hhea", hhea), ("maxp", maxp), ("gasp", gasp),
            ("hmtx", metrics), ("glyf", glyph), ("loca", loca), ("prep", prep ?? []));
        return Assert.IsType<TrueTypeGridFitter>(TrueTypeGridFitter.Create(font, 0));
    }

    private static void Write(byte[] data, int offset, short value) =>
        BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(offset), value);
}
