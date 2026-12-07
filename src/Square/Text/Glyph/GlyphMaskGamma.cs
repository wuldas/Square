using Square.Graphics;

namespace Square.Text.Glyph;

internal static class GlyphMaskGamma
{
    internal const int TableWidth = 256;
    internal const int BucketCount = 8;
    private static readonly byte[] Tables = BuildTables();

    internal static byte[] CopyTables() => (byte[])Tables.Clone();

    internal static byte GetBucket(Brush brush)
    {
        // SkPaintPriv::ComputeLuminanceColor uses middle gray when a brush varies across the text.
        if (brush is not SolidColorBrush solid) return 4;
        var color = solid.Color;
        var luminance = (54 * Expand(color.R >> 5) + 183 * Expand(color.G >> 5) + 19 * Expand(color.B >> 5)) >> 8;
        return (byte)(luminance >> 5);
    }

    internal static void Apply(Span<byte> coverage, byte bucket)
        => Apply(coverage, coverage, bucket);

    internal static RasterizedGlyph CreateCorrected(RasterizedGlyph source, byte bucket)
    {
        var coverage = new byte[source.Coverage.Length];
        Apply(source.Coverage, coverage, bucket);
        return new RasterizedGlyph
        {
            Width = source.Width, Height = source.Height, Stride = source.Stride,
            OffsetX = source.OffsetX, OffsetY = source.OffsetY, AdvanceX = source.AdvanceX, Coverage = coverage
        };
    }

    private static void Apply(ReadOnlySpan<byte> source, Span<byte> destination, byte bucket)
    {
        var table = Tables.AsSpan(bucket * TableWidth, TableWidth);
        for (var i = 0; i < source.Length; i++)
            destination[i] = table[source[i]];
    }

    // SkMaskGamma.h and SkMaskGamma.cpp in Skia 0aa2d542. Default 8-bit sRGB surface props.
    private static byte[] BuildTables()
    {
        const float contrast = 128f / 255; // 0.5 quantized by SkScalerContextRec.
        var tables = new byte[BucketCount * TableWidth];
        for (var bucket = 0; bucket < BucketCount; bucket++)
        {
            var source = Expand(bucket) / 255f;
            var background = 1f - source;
            var linearSource = ToLinear(source);
            var linearBackground = ToLinear(background);
            var adjustedContrast = contrast * linearBackground;
            var table = tables.AsSpan(bucket * TableWidth, TableWidth);
            table[^1] = 255;
            for (var i = 1; i < 255; i++)
            {
                var alpha = i / 255f;
                alpha += (1f - alpha) * adjustedContrast * alpha;
                var linearBlend = linearSource * alpha + linearBackground * (1f - alpha);
                var correctedAlpha = (ToSrgb(linearBlend) - background) / (source - background);
                table[i] = (byte)Math.Clamp(MathF.Floor(255 * correctedAlpha + 0.5f), 0, 255);
            }
        }
        return tables;
    }

    private static int Expand(int bucket) => (bucket << 5) | (bucket << 2) | (bucket >> 1);

    private static float ToLinear(float value) => value <= 0.04045f
        ? value / 12.92f : MathF.Pow((value + 0.055f) / 1.055f, 2.4f);

    private static float ToSrgb(float value) => value <= 0.0031308f
        ? value * 12.92f : 1.055f * MathF.Pow(value, 1f / 2.4f) - 0.055f;
}
