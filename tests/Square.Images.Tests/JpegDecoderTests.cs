using System.Buffers.Binary;
using Xunit;

namespace Square.Images.Tests;

public sealed class JpegDecoderTests
{
    [Fact]
    public void DecodesGrayscaleJpegWithZeroDc()
    {
        var jpeg = CodecTestData.Jpeg(8, 8, 1, [new[] { 0 }]);

        using var document = ImageDecoder.Decode(jpeg);
        var decoded = document.PrimaryBitmap;

        Assert.Equal(8, decoded.Width);
        Assert.Equal(8, decoded.Height);
        for (var i = 0; i < decoded.Pixels.Length; i += 4)
        {
            Assert.Equal(128, decoded.Pixels[i]);
            Assert.Equal(128, decoded.Pixels[i + 1]);
            Assert.Equal(128, decoded.Pixels[i + 2]);
            Assert.Equal(255, decoded.Pixels[i + 3]);
        }
    }

    [Fact]
    public void DecodesYcbcrJpegWithZeroDc()
    {
        var jpeg = CodecTestData.Jpeg(8, 8, 3, [new[] { 0 }, new[] { 0 }, new[] { 0 }]);

        using var document = ImageDecoder.Decode(jpeg);
        var decoded = document.PrimaryBitmap;

        Assert.Equal(8, decoded.Width);
        Assert.Equal(8, decoded.Height);
        for (var i = 0; i < decoded.Pixels.Length; i += 4)
        {
            Assert.Equal(128, decoded.Pixels[i]);
            Assert.Equal(128, decoded.Pixels[i + 1]);
            Assert.Equal(128, decoded.Pixels[i + 2]);
            Assert.Equal(255, decoded.Pixels[i + 3]);
        }
    }

    [Fact]
    public void DecodesYcbcrJpegAndConvertsToRgb()
    {
        var jpeg = CodecTestData.Jpeg(8, 8, 3, [new[] { 64 }, new[] { 0 }, new[] { 0 }]);

        using var document = ImageDecoder.Decode(jpeg);
        var decoded = document.PrimaryBitmap;

        Assert.Equal(8, decoded.Width);
        Assert.Equal(8, decoded.Height);
        for (var i = 0; i < decoded.Pixels.Length; i += 4)
        {
            Assert.Equal(255, decoded.Pixels[i + 3]);
        }
    }

    [Fact]
    public void DecodesGrayscaleJpegWithNonZeroDc()
    {
        var jpeg = CodecTestData.Jpeg(8, 8, 1, [new[] { 8 }]);

        using var document = ImageDecoder.Decode(jpeg);
        var decoded = document.PrimaryBitmap;

        Assert.Equal(8, decoded.Width);
        Assert.Equal(8, decoded.Height);
        for (var i = 0; i < decoded.Pixels.Length; i += 4)
        {
            Assert.Equal(129, decoded.Pixels[i]);
            Assert.Equal(129, decoded.Pixels[i + 1]);
            Assert.Equal(129, decoded.Pixels[i + 2]);
            Assert.Equal(255, decoded.Pixels[i + 3]);
        }
    }

    [Fact]
    public void DecodesGrayscaleJpegWithMultipleMcus()
    {
        var jpeg = CodecTestData.Jpeg(16, 16, 1, [new[] { 8, 16, 24, 32 }]);

        using var document = ImageDecoder.Decode(jpeg);
        var decoded = document.PrimaryBitmap;

        Assert.Equal(16, decoded.Width);
        Assert.Equal(16, decoded.Height);
        var expected = new[] { 129, 130, 131, 132 };
        var block = 0;
        for (var by = 0; by < 2; by++)
            for (var bx = 0; bx < 2; bx++)
            {
                for (var y = 0; y < 8; y++)
                    for (var x = 0; x < 8; x++)
                    {
                        var px = bx * 8 + x;
                        var py = by * 8 + y;
                        var idx = (py * 16 + px) * 4;
                        Assert.Equal(expected[block], decoded.Pixels[idx]);
                    }
                block++;
            }
    }

    [Fact]
    public void DecodesProgressiveColorWithRestartMarkersAndPartialMcus()
    {
        AssertProgressiveMatchesBaseline("color", 23, 17);
    }

    [Fact]
    public void DecodesProgressiveGrayscale()
    {
        AssertProgressiveMatchesBaseline("gray", 17, 9);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DecodesRedProgressiveRgbWithAdobeOrComponentIdentifiers(bool keepAdobe)
    {
        var jpeg = Fixture("adobe-rgb", "progressive");
        if (!keepAdobe)
        {
            var marker = jpeg.AsSpan().IndexOf(new byte[] { 0xFF, 0xEE });
            Assert.True(marker >= 0);
            var end = marker + 2 + BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(marker + 2));
            jpeg = [.. jpeg[..marker], .. jpeg[end..]];
        }
        using var image = ImageDecoder.Decode(jpeg);
        Assert.Equal((16, 16), (image.PrimaryBitmap.Width, image.PrimaryBitmap.Height));
        ReadOnlySpan<byte> red = [0, 0, 255, 255];
        var pixels = image.PrimaryBitmap.Pixels;
        for (var i = 0; i < pixels.Length; i += 4)
            Assert.True(pixels.AsSpan(i, 4).SequenceEqual(red));
    }

    [Fact]
    public void AdobeTransformSelectsRgbForNumericComponentsAndRejectsUnsupportedTransforms()
    {
        var source = CodecTestData.Jpeg(8, 8, 3, [[1016], [-1024], [-1024]]);
        byte[] adobe = [0xFF, 0xEE, 0, 14, .. "Adobe"u8, 0, 100, 0, 0, 0, 0, 0];
        byte[] jpeg = [.. source[..2], .. adobe, .. source[2..]];
        using var red = ImageDecoder.Decode(jpeg);
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, red.PrimaryBitmap.GetPixel(0, 0).ToArray());

        byte[] jfif = [0xFF, 0xE0, 0, 16, .. "JFIF\0"u8, 1, 1, 0, 0, 1, 0, 1, 0, 0];
        byte[] marked = [.. jpeg[..2], .. jfif, .. jpeg[2..]];
        using var jfifImage = ImageDecoder.Decode(marked);
        Assert.Equal(new byte[] { 28, 255, 76, 255 }, jfifImage.PrimaryBitmap.GetPixel(0, 0).ToArray());

        jpeg[2 + adobe.Length - 1] = 1;
        using var ycbcr = ImageDecoder.Decode(jpeg);
        using var unmarked = ImageDecoder.Decode(source);
        Assert.Equal(unmarked.PrimaryBitmap.Pixels, ycbcr.PrimaryBitmap.Pixels);

        jpeg[2 + adobe.Length - 1] = 2;
        Assert.Throws<InvalidDataException>(() => ImageDecoder.Decode(jpeg));
    }

    [Theory]
    [InlineData("color", "progressive", 23 * 17 * 4 + 24 * 64 * sizeof(short))]
    [InlineData("color", "baseline", 23 * 17 * 4 + 24 * 64 * sizeof(short))]
    [InlineData("gray", "progressive", 17 * 9 * 4 + 6 * 64 * sizeof(short))]
    [InlineData("adobe-rgb", "progressive", 16 * 16 * 4 + 12 * 64 * sizeof(short))]
    public void BudgetCountsPaddedBlocksOfEveryComponentAndOutput(string name, string encoding, long bytes)
    {
        var jpeg = Fixture(name, encoding);
        using var image = ImageDecoder.Decode(jpeg, new ImageDecoderOptions { MaxDecodedBytes = bytes });
        Assert.Throws<InvalidDataException>(() => ImageDecoder.Decode(jpeg, new ImageDecoderOptions { MaxDecodedBytes = bytes - 1 }));
    }

    [Fact]
    public void BudgetCountsBothBitmapsDuringExifRotation()
    {
        var jpeg = CodecTestData.JpegWithExifOrientation(16, 8, 1, [[0, 0]], 6);
        const int bitmapBytes = 16 * 8 * 4;
        var budget = new ImageDecoderOptions { MaxDecodedBytes = 2 * bitmapBytes - 1 };
        Assert.Throws<InvalidDataException>(() => ImageDecoder.Decode(jpeg, budget));
        using var raw = ImageDecoder.Decode(jpeg, new ImageDecoderOptions
            { MaxDecodedBytes = budget.MaxDecodedBytes, ExifOrientationPolicy = ExifOrientationPolicy.Ignore });
        using var rotated = ImageDecoder.Decode(jpeg, new ImageDecoderOptions { MaxDecodedBytes = 2 * bitmapBytes });
        Assert.Equal(16, raw.PrimaryBitmap.Width);
        Assert.Equal(8, rotated.PrimaryBitmap.Width);
    }

    [Fact]
    public void DecodeHonorsCancellationAtTheEndOfTheEncodedStream()
    {
        using var cancellation = new CancellationTokenSource();
        using var stream = new CancelOnEofStream(Fixture("color", "progressive"), cancellation);
        var error = Assert.Throws<OperationCanceledException>(() => ImageDecoder.Decode(stream, null, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    private sealed class CancelOnEofStream(byte[] jpeg, CancellationTokenSource cancellation) : MemoryStream(jpeg)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = base.Read(buffer, offset, count);
            if (read == 0) cancellation.Cancel();
            return read;
        }
    }

    [Fact]
    public void AppliesExifOrientationToProgressiveJpeg()
    {
        var jpeg = Fixture("gray", "progressive");
        // Insert an APP1 segment with orientation 6 between SOI and the original segments.
        byte[] oriented = [.. jpeg[..2], 0xFF, 0xE1, 0, 34, .. "Exif\0\0"u8, .. CodecTestData.ExifTiff(6, true), .. jpeg[2..]];
        using var original = ImageDecoder.Decode(jpeg);
        using var rotated = ImageDecoder.Decode(oriented);
        Assert.Equal((9, 17), (rotated.PrimaryBitmap.Width, rotated.PrimaryBitmap.Height));
        Assert.True(rotated.Metadata.OrientationApplied);
        Assert.Equal(original.PrimaryBitmap.GetPixel(0, 0).ToArray(), rotated.PrimaryBitmap.GetPixel(8, 0).ToArray());
    }

    [Fact]
    public void RejectsInvalidProgressionAndRestartSequence()
    {
        var jpeg = Fixture("color", "progressive");
        var scan = jpeg.AsSpan().IndexOf(new byte[] { 0xFF, 0xDA });
        Assert.True(scan > 0);
        var scanLength = (jpeg[scan + 2] << 8) | jpeg[scan + 3];
        jpeg[scan + 1 + scanLength] = 0x10; // DC refinement without an initial DC scan.
        Assert.Throws<InvalidDataException>(() => ImageDecoder.Decode(jpeg));

        jpeg = Fixture("color", "progressive");
        var restart = jpeg.AsSpan().IndexOf(new byte[] { 0xFF, 0xD0 });
        Assert.True(restart > 0);
        jpeg[restart + 1] = 0xD1;
        Assert.Throws<InvalidDataException>(() => ImageDecoder.Decode(jpeg));
    }

    [Fact]
    public void RejectsTruncatedProgressiveJpegAndAppliesDimensionLimit()
    {
        var jpeg = Fixture("color", "progressive");
        Assert.Throws<InvalidDataException>(() => ImageDecoder.Decode(jpeg[..^3]));
        Assert.Throws<InvalidDataException>(() => ImageDecoder.Decode(jpeg, new ImageDecoderOptions { MaxWidth = 22 }));
    }

    private static void AssertProgressiveMatchesBaseline(string name, int width, int height)
    {
        using var progressive = ImageDecoder.Decode(Fixture(name, "progressive"));
        using var baseline = ImageDecoder.Decode(Fixture(name, "baseline"));
        Assert.Equal(ImageFormat.Jpeg, progressive.Format);
        Assert.Equal((width, height), (progressive.PrimaryBitmap.Width, progressive.PrimaryBitmap.Height));
        Assert.Equal(baseline.PrimaryBitmap.Pixels, progressive.PrimaryBitmap.Pixels);
    }

    private static byte[] Fixture(string name, string encoding) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", $"jpeg-{name}-{encoding}.jpg"));

    [Fact]
    public void RejectsTruncatedAndUnsupportedJpeg()
    {
        Assert.Throws<InvalidDataException>(() => ImageDecoder.Decode(new byte[] { 0xFF, 0xD8 }));
        Assert.Throws<InvalidDataException>(() => ImageDecoder.Decode(new byte[] { 0xFF, 0xD8, 0xFF, 0xC0, 0, 4, 8, 0 }));
    }
}
