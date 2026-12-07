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
}
