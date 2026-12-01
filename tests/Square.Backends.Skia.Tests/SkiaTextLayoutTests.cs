using SkiaSharp;
using SkiaSharp.HarfBuzz;
using Square.Graphics;
using Square.Text.Fonts;
using Xunit;

namespace Square.Backends.Skia.Tests;

public sealed class SkiaTextLayoutTests
{
    private static readonly string InterPath = Path.Combine(AppContext.BaseDirectory, "Fonts", "Inter-Regular.ttf");
    private static readonly string CjkPath = Path.Combine(AppContext.BaseDirectory, "Fonts", "NotoSansCJKsc-Regular.otf");

    [Theory]
    [InlineData("AVATAR office e\u0301", "Inter-Regular.ttf", 1f)]
    [InlineData("AVATAR office e\u0301", "Inter-Regular.ttf", 1.5f)]
    [InlineData("中文，排版。", "NotoSansCJKsc-Regular.otf", 1.5f)]
    [InlineData("سلام", null, 1.5f)]
    public async Task WidthAndPixelsMatchSkiaSharpShaper(string text, string? fixture, float dpi)
    {
        var family = OperatingSystem.IsWindows() ? "Arial" : "DejaVu Sans";
        string? path = null;
        if (fixture != null)
        {
            path = Path.Combine(AppContext.BaseDirectory, "Fonts", fixture);
            family = "SquareFixed" + fixture;
            await new FontFace(family, path).LoadAsync();
        }
        using var face = path == null ? SKTypeface.FromFamilyName(family) : SKTypeface.FromFile(path);
        using var font = new SKFont(face, 24) { LinearMetrics = true, Subpixel = true, Edging = SKFontEdging.Antialias };
        using var shaper = new SKShaper(face);
        var expectedWidth = shaper.Shape(text, font).Width;
        var factory = new SkiaBackendFactory();
        using var scope = TextLayoutProviderContext.Push(factory.TextLayoutProvider);
        using var ctx = factory.CreateContext(new RenderContextCreateInfo { CanvasSize = new Size(280, 48), DpiScale = dpi });
        var layout = new TextLayout(text, new Font(family, 24)) { MaxSize = new Size(expectedWidth, 48) };
        Assert.Equal(expectedWidth, layout.Measure().Width, 3);
        Assert.Single(layout.GetVisualLines());
        ctx.Clear(Color.White);
        var origin = new Point(4.25f, 4);
        ctx.DrawText(layout, origin, Brush.FromColor(Color.Black));
        using var actual = ((IRenderBitmapSource)ctx).CaptureBitmap();

        using var expected = new SKBitmap(new SKImageInfo(actual.Width, actual.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(expected);
        using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true, IsDither = true };
        canvas.Clear(SKColors.White);
        canvas.Scale(dpi);
        var metrics = font.Metrics;
        var baseline = (24 * layout.LineHeight - metrics.Ascent - metrics.Descent) / 2;
        canvas.DrawShapedText(shaper, text, origin.X, MathF.Round((origin.Y + baseline) * dpi) / dpi,
            SKTextAlign.Left, font, paint);
        Assert.Contains((byte)0, expected.Bytes);
        Assert.True(expected.Bytes.AsSpan().SequenceEqual(actual.Pixels));
    }

    [Fact]
    public async Task CjkPunctuationStaysWithThePrecedingClusterWhenWrapping()
    {
        await new FontFace("SquareCjkWrap", CjkPath).LoadAsync();
        using var face = SKTypeface.FromFile(CjkPath);
        using var font = new SKFont(face, 20);
        using var shaper = new SKShaper(face);
        using var scope = TextLayoutProviderContext.Push(new SkiaBackendFactory().TextLayoutProvider);
        var layout = new TextLayout("甲乙，丙", new Font("SquareCjkWrap", 20))
            { MaxSize = new Size(shaper.Shape("甲乙", font).Width, 100) };
        var lines = layout.GetVisualLines();
        Assert.Equal(new[] { "甲", "乙，", "丙" }, lines.Select(l => layout.Text[l.LogicalRange.StartOffset..l.LogicalRange.EndOffset]));
        Assert.Equal(shaper.Shape("乙，", font).Width, lines[1].Width, 3);
    }

    [Fact]
    public async Task NarrowLinesKeepUtf16ClustersForCaretAndSelection()
    {
        await new FontFace("SquareClusterInter", InterPath).LoadAsync();
        using var scope = TextLayoutProviderContext.Push(new SkiaBackendFactory().TextLayoutProvider);
        var layout = new TextLayout("e\u0301👩‍💻中\n", new Font("SquareClusterInter", 20)) { MaxSize = new Size(1, 200) };
        Assert.True(layout.TryGetAuthoritativeSnapshot(out var snapshot));
        Assert.Equal(new[] { (0, 2), (2, 7), (7, 8), (9, 9) }, snapshot.Lines.Select(l => (l.StartOffset, l.EndOffset)));
        var emoji = Assert.Single(snapshot.Lines[1].Clusters);
        var visual = layout.GetVisualLines()[1];
        Assert.Equal(visual.Runes, layout.EnumerateVisualRunes(visual.LogicalRange));
        Assert.Equal(emoji.Bounds, Assert.Single(layout.GetSelectionRects(3, 1)));
        Assert.Equal(emoji.Bounds.Position, layout.GetCaretPoint(3));
        Assert.Equal(2, layout.HitTestPoint(new Point(emoji.Bounds.Left, emoji.Bounds.Center.Y)));
        Assert.Equal(7, layout.HitTestPoint(new Point(emoji.Bounds.Right, emoji.Bounds.Center.Y)));
        Assert.Equal(9, layout.HitTestPoint(new Point(0, snapshot.Lines[3].Top + 1)));
    }

    [Fact]
    public async Task LoadingAnExplicitFallbackReplacesTheCachedGlyphRun()
    {
        await new FontFace("SquareTestIcon", Path.Combine(AppContext.BaseDirectory, "Fonts", "iconfont.ttf")).LoadAsync();
        using var scope = TextLayoutProviderContext.Push(new SkiaBackendFactory().TextLayoutProvider);
        var layout = new TextLayout("AV", new Font("SquareTestIcon", 24) { FallbackFamilies = ["SquareLateInter"] });
        Assert.True(layout.TryGetAuthoritativeSnapshot(out var before));
        await new FontFace("SquareLateInter", InterPath).LoadAsync();
        Assert.True(layout.TryGetAuthoritativeSnapshot(out var after));
        Assert.NotSame(before, after);
        using var typeface = SKTypeface.FromFile(InterPath);
        using var font = new SKFont(typeface, 24);
        using var shaper = new SKShaper(typeface);
        Assert.Equal(shaper.Shape("AV", font).Width, after.Size.Width, 3);
    }

    [Fact]
    public async Task KerningDeterminesLineBreakAndChangesWithLayoutInputs()
    {
        await new FontFace("SquareKerningInter", InterPath).LoadAsync();
        using var face = SKTypeface.FromFile(InterPath);
        using var font = new SKFont(face, 24);
        using var shaper = new SKShaper(face);
        using var scope = TextLayoutProviderContext.Push(new SkiaBackendFactory().TextLayoutProvider);
        var width = shaper.Shape("AV", font).Width;
        Assert.True(width < shaper.Shape("A", font).Width + shaper.Shape("V", font).Width);
        var layout = new TextLayout("av", new Font("SquareKerningInter", 24))
            { TextTransform = TextTransformMode.Uppercase, MaxSize = new Size(width, 80) };
        Assert.Equal(width, Assert.Single(layout.GetVisualLines()).Width, 3);
        layout.LetterSpacing = 2;
        Assert.Equal(2, layout.GetVisualLines().Count);
        layout.WhiteSpace = TextWhiteSpaceMode.Nowrap;
        Assert.Equal(width + 4, Assert.Single(layout.GetVisualLines()).Width, 3);
    }
}
