using Square.Graphics;
using Square.Text.Glyph;
using Xunit;

namespace Square.Backends.Tests;

public sealed class GlyphMaskGammaTests
{
    [Fact]
    public void MaskGammaDependsOnTextLuminanceAndPreservesMaskEndpoints()
    {
        var black = GlyphMaskGamma.GetBucket(Brush.FromColor(Color.Black));
        var white = GlyphMaskGamma.GetBucket(Brush.FromColor(Color.White));
        byte[] blackMask = [0, 128, 255];
        byte[] whiteMask = [0, 128, 255];

        GlyphMaskGamma.Apply(blackMask, black);
        GlyphMaskGamma.Apply(whiteMask, white);

        Assert.Equal(new byte[] { 0, 91, 255 }, blackMask);
        Assert.Equal(new byte[] { 0, 188, 255 }, whiteMask);
        Assert.Equal(black, GlyphMaskGamma.GetBucket(Brush.FromColor(Color.FromRgba(0, 0, 0, 64))));
    }

    [Theory]
    [InlineData(255, 196, 134, 51, 255)]
    [InlineData(89, 197, 123, 43, 124)]
    [InlineData(0, 203, 99, 28, 54)]
    public void A8CoverageCompositesPremultipliedSourceOverStraightBgra(byte destinationAlpha,
        byte blue, byte green, byte red, byte alpha)
    {
        var ink = new SkiaMaskColor(Color.FromRgb(30, 100, 200), 153);
        byte[] pixel = [195, 144, 58, destinationAlpha];
        ink.Blend(pixel, 0);
        Assert.Equal(new byte[] { 195, 144, 58, destinationAlpha }, pixel);
        ink.Blend(pixel, 91);
        Assert.Equal(new byte[] { blue, green, red, alpha }, pixel);
    }
}
