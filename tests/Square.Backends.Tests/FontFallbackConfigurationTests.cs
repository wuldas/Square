using System;
using System.Globalization;
using Square.Graphics;
using Square.Text;
using Square.Text.Glyph;
using Xunit;

namespace Square.Backends.Tests;

[CollectionDefinition("Process font fallback", DisableParallelization = true)]
public sealed class ProcessFontFallbackCollection;

[Collection("Process font fallback")]
public sealed class FontFallbackConfigurationTests
{
    [Fact]
    public void Win32CssPreservesAvailableFamiliesInAuthoredOrder()
    {
        if (!OperatingSystem.IsWindows()) return;
        var manager = FontManager.Instance;
        var font = manager.FromCss("'Square Missing Face', Georgia, 'Courier New', serif, 'Segoe UI Symbol'", "24px");
        Assert.Equal("Georgia", font.Family);
        Assert.Equal(["Courier New", "Times New Roman", "Segoe UI Symbol"], font.FallbackFamilies);
        Assert.Same(font.FallbackFamilies, font.WithSize(36).FallbackFamilies);
        Assert.Same(font.FallbackFamilies, font.WithWeight(FontWeight.Bold).FallbackFamilies);
        Assert.Same(font.FallbackFamilies, font.WithStyle(FontStyle.Italic).FallbackFamilies);
        Assert.Equal("Consolas", manager.FromCss("Courier New, sans-serif", null).Family);
        Assert.Equal("Courier New", manager.FromCss("'Courier New', sans-serif", null).Family);
        Assert.Equal("Georgia", manager.FromCss("'serif', Georgia, sans-serif", null).Family);
    }

    [Theory]
    [InlineData(FontWeight.Normal)]
    [InlineData(FontWeight.SemiBold)]
    public void Win32HanFallbackShapesTranslationWithTheRegisteredChineseFace(FontWeight weight)
    {
        if (!OperatingSystem.IsWindows()) return;
        var chinese = WindowsFontFiles.Resolve("Microsoft YaHei UI", weight, FontStyle.Normal);
        if (chinese?.AcquireFontInfo() is not { } expected) return;

        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
            const string text = "翻译留";
            var layout = new TextLayout(text, new Font("Segoe UI", 14, weight));
            Assert.True(OpenTypeTextLayoutProvider.Shared.TryCreateLayout(layout, out var snapshot));
            var paragraph = Assert.IsType<ShapedParagraph<FontEntry>>(snapshot);
            Assert.Equal(text.Length, paragraph.Glyphs.Count);
            for (var i = 0; i < text.Length; i++)
            {
                var glyph = paragraph.Glyphs[i];
                Assert.Equal(chinese.Family, glyph.Face.Family);
                Assert.Equal(chinese.Weight, glyph.Face.Weight);
                Assert.Equal(chinese.GetFaceIndex(chinese.GetData()!), glyph.Face.GetFaceIndex(glyph.Face.GetData()!));
                Assert.Equal(expected.GetGlyph(text[i]), glyph.Index);
            }
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [Fact]
    public void Win32HanFallbackFollowsUiLanguageAndChecksCoverage()
    {
        if (!OperatingSystem.IsWindows()) return;
        var previous = CultureInfo.CurrentUICulture;
        var layout = new TextLayout("留", new Font("Segoe UI", 14));
        try
        {
            foreach (var (locale, family) in new[] { ("zh-CN", "Microsoft YaHei UI"), ("zh-HK", "Microsoft JhengHei UI"),
                ("ja-JP", "Yu Gothic UI"), ("ko-KR", "Malgun Gothic") })
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(locale);
                if (WindowsFontFiles.Resolve(family, FontWeight.Normal, FontStyle.Normal)?.AcquireFontInfo()?.GetGlyph('留') is > 0)
                    Assert.Equal(family, ShapedFamily(layout));
            }
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
            var simplified = WindowsFontFiles.Resolve("Microsoft YaHei UI", FontWeight.Normal, FontStyle.Normal)?.AcquireFontInfo();
            var traditional = WindowsFontFiles.Resolve("Microsoft JhengHei UI", FontWeight.Normal, FontStyle.Normal)?.AcquireFontInfo();
            if (simplified?.GetGlyph(0xf951) == 0 && traditional?.GetGlyph(0xf951) is > 0)
                Assert.Equal("Microsoft JhengHei UI", ShapedFamily(new TextLayout("\uf951", layout.Font)));
            if (WindowsFontFiles.Resolve("SimSun-ExtB", FontWeight.Normal, FontStyle.Normal)?.AcquireFontInfo()?.GetGlyph(0x2000b) is > 0)
                Assert.Equal("SimSun-ExtB", ShapedFamily(new TextLayout("\U0002000b", layout.Font)));
            if (WindowsFontFiles.Resolve("Malgun Gothic", FontWeight.Normal, FontStyle.Normal)?.AcquireFontInfo()?.GetGlyph('留') is > 0)
                Assert.Equal("Malgun Gothic", ShapedFamily(new TextLayout("留", new Font("Segoe UI", 14) { FallbackFamilies = ["Malgun Gothic"] })));
        }
        finally { CultureInfo.CurrentUICulture = previous; }

        static string ShapedFamily(TextLayout text)
        {
            Assert.True(OpenTypeTextLayoutProvider.Shared.TryCreateLayout(text, out var snapshot));
            return Assert.Single(Assert.IsType<ShapedParagraph<FontEntry>>(snapshot).Glyphs).Face.Family;
        }
    }

    [Fact]
    public void Win32ShapedHanUsesTheSameInstalledFaceAsSingleGlyphRendering()
    {
        if (!OperatingSystem.IsWindows()) return;
        var family = WindowsFontFiles.ScriptFallbacks(new System.Text.Rune('高'))[0];
        var installed = WindowsFontFiles.Resolve(family, FontWeight.Normal, FontStyle.Normal);
        if (installed?.AcquireFontInfo() is not { } face) return;

        var font = new Font("Arial", 20);
        var layout = new TextLayout("高口", font);
        Assert.True(OpenTypeTextLayoutProvider.Shared.TryCreateLayout(layout, out var snapshot));
        var paragraph = Assert.IsType<ShapedParagraph<FontEntry>>(snapshot);
        Assert.Equal(2, paragraph.Glyphs.Count);
        var rasterizer = new SystemGlyphRasterizer();
        for (var i = 0; i < layout.Text.Length; i++)
        {
            var glyph = paragraph.Glyphs[i];
            Assert.Equal(family, glyph.Face.Family);
            Assert.Same(FontCollection.Shared.ResolveGlyph(font, new System.Text.Rune(layout.Text[i]), true), glyph.Face);
            Assert.Equal(face.GetGlyph(layout.Text[i]), glyph.Index);
            var mask = OpenTypeTextLayoutProvider.Shared.Rasterize(glyph.Face, glyph.Index, font.Size);
            Assert.Equal(rasterizer.Rasterize(font, layout.Text[i])!.Coverage, mask!.Coverage);
        }
    }

    [Fact]
    public void Win32LocalFallbackPrecedesProcessFallbackAndPreservesPrimaryGlyphs()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string missing = "Square Missing Face";
        var manager = FontManager.Instance;
        var rasterizer = new SystemGlyphRasterizer();
        var oldFamilies = manager.DefaultFallbackFamilies;
        var configured = new[] { "Times New Roman" };
        var times = rasterizer.Rasterize(new Font("Times New Roman", 24), 'W');
        var courier = rasterizer.Rasterize(new Font("Courier New", 24), 'W');
        Assert.NotNull(times);
        Assert.NotNull(courier);
        Assert.False(times.Coverage.AsSpan().SequenceEqual(courier.Coverage));

        try
        {
            manager.DefaultFallbackFamilies = configured;
            configured[0] = "Courier New";
            Assert.Equal(times.Coverage, rasterizer.Rasterize(new Font(missing, 24), 'W')?.Coverage);

            var local = new Font(missing, 24) { FallbackFamilies = ["Square Also Missing", "Courier New"] };
            Assert.Equal(courier.Coverage, rasterizer.Rasterize(local, 'W')?.Coverage);

            var primary = new Font("Times New Roman", 24) { FallbackFamilies = ["Courier New"] };
            Assert.Equal(times.Coverage, rasterizer.Rasterize(primary, 'W')?.Coverage);
        }
        finally
        {
            manager.DefaultFallbackFamilies = oldFamilies;
        }
    }
}
