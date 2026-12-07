using System.Numerics;
using System.Text;
using SkiaSharp;
using SkiaSharp.HarfBuzz;
using Square.Backends;
using Square.Graphics;
using Square.Text.Fonts;
using Xunit;

namespace Square.Backends.Skia.Tests;

[Collection("Skia font registry")]
public sealed class SkiaTextLayoutTests
{
    private static readonly string InterPath = Path.Combine(AppContext.BaseDirectory, "Fonts", "Inter-Regular.ttf");
    private static readonly string CjkPath = Path.Combine(AppContext.BaseDirectory, "Fonts", "NotoSansCJKsc-Regular.otf");

    [Theory]
    [InlineData("AVATAR office e\u0301", "Inter-Regular.ttf")]
    [InlineData("甲乙，丙中文。", "NotoSansCJKsc-Regular.otf")]
    public async Task SoftwareMatchesSkiaShapedLinesAndSelection(string text, string fixture)
    {
        var family = "SquareSoftwareShape-" + fixture;
        await new FontFace(family, Path.Combine(AppContext.BaseDirectory, "Fonts", fixture)).LoadAsync();
        var layout = new TextLayout(text, new Font(family, 24)) { MaxSize = new Size(96, 100) };
        ITextLayoutSnapshot expected;
        using (TextLayoutProviderContext.Push(new SkiaBackendFactory().TextLayoutProvider))
            Assert.True(layout.TryGetAuthoritativeSnapshot(out expected));

        var factory = new RenderBackendFactory();
        using var scope = TextLayoutProviderContext.Push(factory.TextLayoutProvider);
        Assert.True(layout.TryGetAuthoritativeSnapshot(out var actual));
        Assert.Equal(expected.Size, actual.Size);
        Assert.True(actual.Lines.Count > 1);
        Assert.Equal(expected.Lines.Select(line => (line.StartOffset, line.EndOffset, line.Width)),
            actual.Lines.Select(line => (line.StartOffset, line.EndOffset, line.Width)));
        for (var i = 0; i < expected.Lines.Count; i++)
            Assert.Equal(expected.Lines[i].Baseline, actual.Lines[i].Baseline, 3);
        foreach (var offset in Enumerable.Range(0, text.Length + 1))
            Assert.Equal(expected.GetCaretPoint(offset), actual.GetCaretPoint(offset));
        Assert.Equal(expected.GetSelectionRects(0, text.Length), actual.GetSelectionRects(0, text.Length));

        using var context = factory.CreateContext(new RenderContextCreateInfo { CanvasSize = new Size(112, 100), DpiScale = 1.5f });
        context.DrawText(layout, new Point(4.25f, 4), Brush.FromColor(Color.Black));
        using var shaped = ((IRenderBitmapSource)context).CaptureBitmap();
        Assert.Contains((byte)255, shaped.Pixels);
        if (fixture != "Inter-Regular.ttf") return;
        context.Clear(Color.Transparent);
        using (TextLayoutProviderContext.Suppress())
            context.DrawText(layout, new Point(4.25f, 4), Brush.FromColor(Color.Black));
        using var independentCharacters = ((IRenderBitmapSource)context).CaptureBitmap();
        Assert.False(shaped.Pixels.AsSpan().SequenceEqual(independentCharacters.Pixels));
    }

    [Theory]
    [InlineData(FontWeight.Normal, Square.Graphics.FontStyle.Normal)]
    [InlineData(FontWeight.Medium, Square.Graphics.FontStyle.Normal)]
    [InlineData(FontWeight.Bold, Square.Graphics.FontStyle.Normal)]
    [InlineData(FontWeight.Bold, Square.Graphics.FontStyle.Italic)]
    public void WindowsSystemFacesMatchSkiaForRequestedStyle(FontWeight weight, Square.Graphics.FontStyle style)
    {
        if (!OperatingSystem.IsWindows()) return;
        var layout = new TextLayout("AVATAR office e\u0301", new Font("Arial", 24, weight, style));
        ITextLayoutSnapshot expected;
        using (TextLayoutProviderContext.Push(new SkiaBackendFactory().TextLayoutProvider))
            Assert.True(layout.TryGetAuthoritativeSnapshot(out expected));

        using var scope = TextLayoutProviderContext.Push(new RenderBackendFactory().TextLayoutProvider);
        Assert.True(layout.TryGetAuthoritativeSnapshot(out var actual));
        Assert.Equal(expected.Size, actual.Size);
        Assert.Equal(expected.Lines[0].Baseline, actual.Lines[0].Baseline, 3);
        Assert.Equal(expected.GetSelectionRects(0, layout.Text.Length), actual.GetSelectionRects(0, layout.Text.Length));
    }

    [Theory]
    [Trait("Category", "WindowsRenderingMetrics")]
    [InlineData("音", 11)]
    [InlineData("音效", 12)]
    public void HintedHanInkUsesTheSamePixelBoundsAsSkia(string text, int size)
    {
        if (!OperatingSystem.IsWindows()) return;
        const string family = "Microsoft YaHei UI";
        using var face = SKTypeface.FromFamilyName(family);
        if (face?.FamilyName != family) return;
        var layout = new TextLayout(text, new Font(family, size));
        ITextLayoutSnapshot expected;
        using (TextLayoutProviderContext.Push(new SkiaBackendFactory().TextLayoutProvider))
            Assert.True(layout.TryGetAuthoritativeSnapshot(out expected));
        using var scope = TextLayoutProviderContext.Push(new RenderBackendFactory().TextLayoutProvider);
        Assert.True(layout.TryGetAuthoritativeSnapshot(out var actual));
        Assert.Equal(expected.InkBounds, actual.InkBounds);
    }

    [Fact]
    public async Task LargeLayoutReusesItsSnapshotUntilInputsChange()
    {
        const string family = "SquareLargeLayout";
        await new FontFace(family, InterPath).LoadAsync();
        var layout = new TextLayout(new string('a', 65537), new Font(family, 16));
        foreach (var provider in new[] { new RenderBackendFactory().TextLayoutProvider, new SkiaBackendFactory().TextLayoutProvider })
        {
            using var scope = TextLayoutProviderContext.Push(provider);
            layout.MaxSize = new Size(600, 800);
            Assert.True(layout.TryGetAuthoritativeSnapshot(out var first));
            Assert.True(layout.TryGetAuthoritativeSnapshot(out var again));
            Assert.Same(first, again);
            layout.MaxSize = new Size(300, 800);
            Assert.True(layout.TryGetAuthoritativeSnapshot(out var narrower));
            Assert.True(narrower.Lines.Count > first.Lines.Count);
        }
    }

    [Fact]
    public async Task SoftwareTransformsGlyphCoverageWithThePen()
    {
        const string family = "SquareTransformMask";
        await new FontFace(family, InterPath).LoadAsync();
        var layout = new TextLayout("L", new Font(family, 24));
        var factory = new RenderBackendFactory();
        using var scope = TextLayoutProviderContext.Push(factory.TextLayoutProvider);
        using var context = factory.CreateContext(new RenderContextCreateInfo { CanvasSize = new Size(160, 160), DpiScale = 1 });
        var normal = InkSize(Matrix3x2.Identity);
        Assert.True(normal.Width > 0 && normal.Height > normal.Width);
        var scaled = InkSize(Matrix3x2.CreateScale(2));
        Assert.InRange(scaled.Width, normal.Width * 2 - 2, normal.Width * 2 + 2);
        Assert.InRange(scaled.Height, normal.Height * 2 - 2, normal.Height * 2 + 2);
        var rotated = InkSize(Matrix3x2.CreateScale(2, 1) * Matrix3x2.CreateRotation(MathF.PI / 2) * Matrix3x2.CreateTranslation(100, 0));
        Assert.InRange(rotated.Width, normal.Height - 2, normal.Height + 2);
        Assert.InRange(rotated.Height, normal.Width * 2 - 2, normal.Width * 2 + 2);

        Size InkSize(Matrix3x2 transform)
        {
            context.Clear(Color.White);
            context.PushTransform(transform);
            context.DrawText(layout, new Point(10, 10), Brush.FromColor(Color.Black));
            context.PopTransform();
            using var bitmap = ((IRenderBitmapSource)context).CaptureBitmap();
            var ink = Rect.Empty;
            for (var y = 0; y < bitmap.Height; y++)
            for (var x = 0; x < bitmap.Width; x++)
            {
                if (bitmap.GetPixel(x, y)[0] >= 190) continue;
                var pixel = new Rect(x, y, 1, 1);
                ink = ink.IsEmpty ? pixel : Rect.Union(ink, pixel);
            }
            return new Size(ink.Width, ink.Height);
        }
    }

    [Fact]
    public async Task SoftwareCanReuseAShapingFontAfterManagedMemoryCompaction()
    {
        const string family = "SquareSoftwareCachedIcon";
        await new FontFace(family, Path.Combine(AppContext.BaseDirectory, "Fonts", "iconfont.ttf")).LoadAsync();
        using var scope = TextLayoutProviderContext.Push(new RenderBackendFactory().TextLayoutProvider);
        var font = new Font(family, 24);
        Assert.True(new TextLayout("A", font).TryGetAuthoritativeSnapshot(out var first));

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);

        Assert.True(new TextLayout("AA", font).TryGetAuthoritativeSnapshot(out var second));
        Assert.True(first.Size.Width > 0);
        Assert.Equal(first.Size.Width * 2, second.Size.Width);
    }

    [Theory]
    [InlineData("AVATAR office e\u0301", "Inter-Regular.ttf", 1f)]
    [InlineData("AVATAR office e\u0301", "Inter-Regular.ttf", 1.5f)]
    [InlineData("中文，排版。", "NotoSansCJKsc-Regular.otf", 1.5f)]
    [InlineData("سلام", null, 1.5f)]
    public async Task WidthAndPixelsMatchSkiaSharpShaper(string text, string? fixture, float dpi)
    {
        var path = fixture == null ? null : Path.Combine(AppContext.BaseDirectory, "Fonts", fixture);
        using var face = path == null ? SKFontManager.Default.MatchCharacter(text[0]) : SKTypeface.FromFile(path);
        Assert.NotNull(face);
        var family = face.FamilyName;
        if (path != null)
        {
            family = "SquareFixed" + fixture;
            await new FontFace(family, path).LoadAsync();
        }
        using var font = new SKFont(face, 24) { LinearMetrics = true, Subpixel = true, Edging = SKFontEdging.Antialias };
        Assert.All(text.EnumerateRunes(), rune => Assert.True(font.ContainsGlyph(rune.Value)));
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
