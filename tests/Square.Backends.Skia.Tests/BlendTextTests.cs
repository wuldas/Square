using System.Numerics;
using Square.Backends;
using Square.Graphics;
using Square.Text.Fonts;
using Xunit;

namespace Square.Backends.Skia.Tests;

[Collection("Skia font registry")]
public sealed class BlendTextTests
{
    // Generated independently with bl_font_shape and bl_context_fill_glyph_run_d_rgba32 in Blend2D 0.21.2.
    [Theory]
    [InlineData("Inter-Regular.ttf", "AVATAR office", 114.5625f, 15.420313f, 93, 6, 22, 56, 10, 70)]
    [InlineData("Inter-Regular.ttf", "R", 10.546875f, 15.420313f, 5, 7, 74, 5, 16, 87)]
    [InlineData("NotoSansCJKsc-Regular.otf", "音效", 32f, 16.576f, 12, 6, 63, 23, 7, 68)]
    public async Task DesignAdvancesAndClippedOutlinesMatchNativeReference(string file, string text, float width,
        float baseline, int x1, int y1, int ink1, int x2, int y2, int ink2)
    {
        var family = "Blend outline fixture " + file;
        await new FontFace(family, Path.Combine(AppContext.BaseDirectory, "Fonts", file)).LoadAsync();
        var factory = new RenderBackendFactory { UseBlend2DText = true };
        using var scope = TextLayoutProviderContext.Push(factory.TextLayoutProvider);
        var layout = new TextLayout(text, new Font(family, 16));
        Assert.True(layout.TryGetAuthoritativeSnapshot(out var snapshot));
        var line = Assert.Single(snapshot.Lines);
        Assert.Equal(width, line.Width, 4);
        Assert.Equal(baseline, line.Baseline, 4);
        Assert.Equal(width, snapshot.GetCaretPoint(text.Length).X, 4);

        using var context = factory.CreateContext(new RenderContextCreateInfo { CanvasSize = new Size(192, 36), DpiScale = 1 });
        // Scroll a partially visible glyph into view. A retained outline must not keep its old clip or phase.
        context.PushClip(new Rect(0, 0, 6.5f, 12));
        context.DrawText(layout, new Point(1.875f, -2.25f), Brush.FromColor(Color.White));
        context.PopClip();
        context.Clear(Color.Black);
        context.PushClip(new Rect(5.625f, 1.25f, 177.25f, 30));
        context.DrawText(layout, new Point(4.125f, 3.375f), Brush.FromColor(Color.White));
        context.PopClip();
        using var image = ((IRenderBitmapSource)context).CaptureBitmap();
        Assert.Equal(ink1, image.GetRow(y1)[4 * x1]);
        Assert.Equal(ink2, image.GetRow(y2)[4 * x2]);
        Assert.Equal(0, image.GetRow(y1)[4 * 4]);
    }

    [Theory]
    [InlineData(11, 1, 1, true)]
    [InlineData(15, 1, 1, true)]
    [InlineData(15.01f, 1, 1, false)]
    [InlineData(12, 1.25f, 1, true)]
    [InlineData(13, 1.25f, 1, false)]
    [InlineData(11, 1.5f, 1, false)]
    [InlineData(10, 1, 1.5f, true)]
    [InlineData(11, 1, 1.5f, false)]
    public async Task AliasingUsesTheInclusiveDeviceSizeAndPreservesBrushAlpha(float size, float dpi,
        float zoom, bool aliased)
    {
        const string family = "Blend alias fixture";
        await new FontFace(family, Path.Combine(AppContext.BaseDirectory, "Fonts", "Inter-Regular.ttf")).LoadAsync();
        var layout = new TextLayout("Reine", new Font(family, size));
        using var reference = Render(0);
        using var actual = Render(15);
        var alphas = actual.Pixels.Where((_, i) => i % 4 == 3).Distinct().ToArray();
        Assert.Contains((byte)0, alphas);
        Assert.Contains((byte)128, alphas);
        Assert.Equal(aliased, alphas.Length == 2);
        Assert.Equal(!aliased, reference.Pixels.AsSpan().SequenceEqual(actual.Pixels));

        Bitmap Render(float cutoff)
        {
            var factory = new RenderBackendFactory { UseBlend2DText = true, AliasedTextMaxDevicePixels = cutoff };
            using var scope = TextLayoutProviderContext.Push(factory.TextLayoutProvider);
            using var ctx = factory.CreateContext(new RenderContextCreateInfo { CanvasSize = new Size(100, 48), DpiScale = dpi });
            ctx.Clear(Color.Transparent);
            ctx.PushTransform(Matrix3x2.CreateScale(zoom));
            ctx.DrawText(layout, new Point(3.25f, 2.5f), Brush.FromColor(Color.FromRgba(60, 90, 80, 128)));
            ctx.PopTransform();
            return ((IRenderBitmapSource)ctx).CaptureBitmap();
        }
    }

    [Theory]
    [InlineData(15f, 1f, true)]
    [InlineData(12f, 1.25f, true)]
    [InlineData(10f, 1.5f, true)]
    [InlineData(15.01f, 1f, false)]
    [InlineData(11f, 1.5f, false)]
    public async Task SmallSkiaTextUsesBlendLayoutAndIncludesTheDevicePixelBoundary(float size, float dpi, bool usesSkia)
    {
        const string family = "Skia paint with Blend layout";
        await new FontFace(family, Path.Combine(AppContext.BaseDirectory, "Fonts", "Inter-Regular.ttf")).LoadAsync();
        var factory = new RenderBackendFactory { UseBlend2DText = true, SkiaTextMaxDevicePixels = 0 };
        using var scope = TextLayoutProviderContext.Push(factory.TextLayoutProvider);
        var text = new TextLayout("AV Reine", new Font(family, size));
        Assert.True(text.TryGetAuthoritativeSnapshot(out var layout));
        var info = new RenderContextCreateInfo { CanvasSize = new Size(120, 40), DpiScale = dpi };
        using var baseline = factory.CreateContext(info);
        using var hybrid = new RenderBackendFactory { UseBlend2DText = true, SkiaTextMaxDevicePixels = 15 }.CreateContext(info);
        using var blendImage = Draw(baseline);
        using var hybridImage = Draw(hybrid);
        Assert.Equal(!usesSkia, blendImage.Pixels.AsSpan().SequenceEqual(hybridImage.Pixels));
        Assert.True(text.TryGetAuthoritativeSnapshot(out var paintedLayout));
        Assert.Same(layout, paintedLayout);

        // A fractional dirty rectangle must produce the same visible pixels as a full paint.
        hybrid.PushClip(new Rect(10.25f, 0, 24, 35));
        using var clipped = Draw(hybrid);
        hybrid.PopClip();
        for (var x = (int)MathF.Ceiling(10.25f * dpi); x < (int)MathF.Floor(34.25f * dpi); x++)
        for (var y = 0; y < (int)(35 * dpi); y++)
            Assert.True(hybridImage.GetPixel(x, y).SequenceEqual(clipped.GetPixel(x, y)));

        Bitmap Draw(IRenderContext context)
        {
            context.Clear(Color.Transparent);
            context.DrawText(text, new Point(2.25f, 3.75f), Brush.FromColor(Color.FromRgba(39, 86, 73, 182)));
            return ((IRenderBitmapSource)context).CaptureBitmap();
        }
    }
}
