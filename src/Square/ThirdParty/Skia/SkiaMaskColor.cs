// Adapted from Skia 0aa2d542, src/opts/SkBlitMask_opts.h:357–393 and src/base/SkVx.h:823–830.
// Copyright 2015 Google Inc. See LICENSE.txt (BSD 3-Clause).
using Square.Graphics;

namespace Square.Text.Glyph;

internal readonly struct SkiaMaskColor(Color color, byte alpha)
{
    private readonly byte _alpha = alpha;
    private readonly byte _blue = Premultiply(color.B, alpha);
    private readonly byte _green = Premultiply(color.G, alpha);
    private readonly byte _red = Premultiply(color.R, alpha);

    internal void Blend(Span<byte> pixel, byte coverage)
    {
        var sourceAlpha = Scale(_alpha, coverage);
        if (sourceAlpha == 0) return;
        var inverse = 255 - sourceAlpha;
        var destinationAlpha = pixel[3];
        if (destinationAlpha == 255)
        {
            pixel[0] = (byte)(Scale(_blue, coverage) + Scale(pixel[0], inverse));
            pixel[1] = (byte)(Scale(_green, coverage) + Scale(pixel[1], inverse));
            pixel[2] = (byte)(Scale(_red, coverage) + Scale(pixel[2], inverse));
            return;
        }

        // Skia composites premultiplied colors. Square's layer buffers store straight BGRA.
        var alpha = sourceAlpha + Scale(destinationAlpha, inverse);
        pixel[0] = Channel(_blue, pixel[0], coverage, destinationAlpha, inverse, alpha);
        pixel[1] = Channel(_green, pixel[1], coverage, destinationAlpha, inverse, alpha);
        pixel[2] = Channel(_red, pixel[2], coverage, destinationAlpha, inverse, alpha);
        pixel[3] = (byte)alpha;
    }

    private static int Scale(byte value, int factor) => value * (factor + 1) >> 8;
    private static byte Premultiply(byte value, byte alpha) => (byte)((value * alpha + 127) / 255);

    private static byte Channel(byte source, byte destination, byte coverage, byte destinationAlpha, int inverse, int alpha)
    {
        var premultiplied = Scale(source, coverage) + Scale(Premultiply(destination, destinationAlpha), inverse);
        return (byte)Math.Min(255, (premultiplied * 255 + alpha / 2) / alpha);
    }
}
