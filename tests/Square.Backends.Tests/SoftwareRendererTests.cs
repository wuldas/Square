using System;
using System.Collections.Generic;
using Square.Backends;
using Square.CSS.Engine;
using Square.Controls;
using Square.Extensions.RichText;
using Square.Graphics;
using Square.Graphics.Svg;
using Square.Hosting;
using Square.UI.Svg;
using Square.Rendering;
using Square.Text.Glyph;
using Square.UI;
using System.Numerics;
using Xunit;

namespace Square.Backends.Tests;

public class SoftwareRendererTests
{
    private static byte BlendOpaque(byte source, byte sourceAlpha, byte destination)
        => (byte)((source * sourceAlpha + destination * (255 - sourceAlpha) + 127) / 255);

    private static RenderContext CreateContext(int w, int h)
    {
        var bmp = new Bitmap(w, h);
        return new RenderContext(bmp, 1f);
    }

    private static void Render(Element element, IRenderContext context)
    {
        var tree = new DisplayTree();
        tree.BuildFrom(element);
        tree.Render(context);
    }

    [Fact]
    public void SoftwareRendererSupportsPartialRendering()
    {
        using var context = CreateContext(4, 4);
        Assert.True(context.SupportsPartialRendering);
    }

    [Fact]
    public void RotatedSolidRectanglePaintsItsSilhouetteNotItsAxisAlignedBounds()
    {
        using var context = CreateContext(40, 40);
        context.Clear(Color.White);
        context.PushTransform(Matrix3x2.CreateRotation(MathF.PI / 4, new Vector2(20, 20)));
        context.FillRect(new Rect(12, 16, 16, 8), new SolidColorBrush(Color.Red));
        context.PopTransform();

        var bitmap = context.GetBitmap();
        Assert.Equal(Color.White.G, bitmap.GetPixel(12, 12)[1]);
        Assert.Equal(Color.Red.G, bitmap.GetPixel(17, 13)[1]);
        Assert.Equal(Color.Red.G, bitmap.GetPixel(20, 20)[1]);
    }

    [Fact]
    public void RendersSvgImageThroughImageControl()
    {
        using var context = CreateContext(40, 40);
        context.Clear(Color.White);
        using var svg = SvgImage.Parse("""
            <svg viewBox="0 0 20 20">
              <rect width="20" height="20" fill="#123456" />
              <circle cx="10" cy="10" r="4" fill="#ffffff" />
            </svg>
            """);
        var image = new Square.Controls.Image { ImageContent = svg, Geometry = new Rect(0, 0, 40, 40) };

        image.Paint(context);

        var corner = context.GetBitmap().GetPixel(2, 2);
        var center = context.GetBitmap().GetPixel(20, 20);
        Assert.Equal((byte)0x12, corner[2]);
        Assert.Equal((byte)0x34, corner[1]);
        Assert.Equal((byte)0x56, corner[0]);
        Assert.Equal((byte)255, center[2]);
        Assert.Equal((byte)255, center[1]);
        Assert.Equal((byte)255, center[0]);
    }

    [Fact]
    public void RendersSvgDocumentElementTree()
    {
        using var context = CreateContext(40, 40);
        context.Clear(Color.White);
        var svg = new SVGSVGElement { Geometry = new Rect(0, 0, 40, 40) };
        svg.SetProperty("ViewBox", "0 0 20 20");
        var group = new SVGGElement();
        group.SetProperty("Fill", "#123456");
        var rect = new SVGRectElement();
        rect.SetProperty("Width", 20);
        rect.SetProperty("Height", 20);
        var circle = new SVGCircleElement();
        circle.SetProperty("CenterX", 10);
        circle.SetProperty("CenterY", 10);
        circle.SetProperty("Radius", 4);
        circle.SetProperty("Fill", "#ffffff");
        group.Children.Add(rect);
        group.Children.Add(circle);
        svg.Children.Add(group);

        svg.Paint(context);

        var corner = context.GetBitmap().GetPixel(2, 2);
        var center = context.GetBitmap().GetPixel(20, 20);
        Assert.Equal((byte)0x12, corner[2]);
        Assert.Equal((byte)0x34, corner[1]);
        Assert.Equal((byte)0x56, corner[0]);
        Assert.Equal((byte)255, center[2]);
        Assert.Equal((byte)255, center[1]);
        Assert.Equal((byte)255, center[0]);
    }

    [Fact]
    public void RendersSvgDocumentPathAndPolygonGeometry()
    {
        using var context = CreateContext(80, 40);
        context.Clear(Color.White);
        var svg = new SVGSVGElement { Geometry = new Rect(0, 0, 80, 40) };
        svg.SetProperty("ViewBox", "0 0 80 40");

        var path = new SVGPathElement();
        path.SetProperty("Data", "M 5 5 L 35 5 L 20 35 Z");
        path.SetProperty("Fill", "#123456");
        svg.Children.Add(path);

        var polygon = new SVGPolygonElement();
        polygon.SetProperty("Points", "45,5 75,5 60,35");
        polygon.SetProperty("Fill", "none");
        polygon.SetProperty("Stroke", "#654321");
        polygon.SetProperty("StrokeWidth", 3);
        svg.Children.Add(polygon);

        svg.Paint(context);

        var pathInterior = context.GetBitmap().GetPixel(20, 15);
        var polygonEdge = context.GetBitmap().GetPixel(60, 34);
        Assert.Equal((byte)0x12, pathInterior[2]);
        Assert.Equal((byte)0x34, pathInterior[1]);
        Assert.Equal((byte)0x56, pathInterior[0]);
        Assert.Equal((byte)0x65, polygonEdge[2]);
        Assert.Equal((byte)0x43, polygonEdge[1]);
        Assert.Equal((byte)0x21, polygonEdge[0]);
    }

    [Fact]
    public void PresentSubmitsFrameBuffer()
    {
        Bitmap? presented = null;
        var bitmap = new Bitmap(4, 4);
        var context = new RenderContext(bitmap, 1f, frame => presented = frame);

        context.Present();

        Assert.Same(bitmap, presented);
    }

    [Fact]
    public void CaptureBitmapReturnsIndependentFrameCopy()
    {
        var context = CreateContext(4, 4);
        context.Clear(Color.Red);

        using var captured = ((IRenderBitmapSource)context).CaptureBitmap();
        context.Clear(Color.Blue);

        Assert.Equal(255, captured.Pixels[2]);
        Assert.Equal(0, captured.Pixels[0]);
        Assert.Equal(255, context.GetBitmap().Pixels[0]);
        Assert.NotSame(captured.Pixels, context.GetBitmap().Pixels);
    }

    [Fact]
    public void SoftwareSurfaceSupportsPaddedStrideCaptureAndPresent()
    {
        var surface = new TestSoftwareSurface(5, 3, 32);
        var context = new RenderContext(surface, new Size(5, 3), 1f);
        context.Clear(Color.Red);
        context.Present([new Rect(1, 1, 2, 1)]);

        using var captured = context.CaptureBitmap();
        Assert.Equal(255, captured.GetPixel(4, 2)[2]);
        Assert.Equal(0, surface.Rows[0][20]);
        Assert.Equal(new Rect(1, 1, 2, 1), Assert.Single(surface.LastDirtyRects!));
    }

    [Fact]
    public void RenderContextResizesAndDisposesOwnedSoftwareSurface()
    {
        var surface = new TestSoftwareSurface(2, 2, 16);
        var context = new RenderContext(surface, new Size(2, 2), 1f);

        context.Resize(new Size(7, 5));
        context.Dispose();

        Assert.Equal(7, surface.Width);
        Assert.Equal(5, surface.Height);
        Assert.Equal(1, surface.ResizeCount);
        Assert.Equal(1, surface.DisposeCount);
    }

    [Fact]
    public void ResizeRecreatesFrameBufferAtNewCanvasSize()
    {
        Bitmap? presented = null;
        var original = new Bitmap(10, 10);
        var context = new RenderContext(original, 1f, frame => presented = frame);

        context.Resize(new Size(320, 180));
        context.Clear(Color.Blue);
        context.Present();

        Assert.Equal(new Size(320, 180), context.CanvasSize);
        Assert.NotSame(original, context.GetBitmap());
        Assert.Same(context.GetBitmap(), presented);
        Assert.Equal(255, presented!.Pixels[0]);
    }

    [Fact]
    public void DpiScaleKeepsLogicalCanvasAndRasterizesToPhysicalPixels()
    {
        var bitmap = new Bitmap(20, 10);
        var context = new RenderContext(bitmap, new Size(10, 5), 2f);

        context.Clear(Color.Transparent);
        context.FillRect(new Rect(1, 1, 2, 2), new SolidColorBrush(Color.Red));

        Assert.Equal(new Size(10, 5), context.CanvasSize);
        Assert.Equal(2f, context.DpiScale);
        Assert.Equal(0, bitmap.Pixels[(1 * bitmap.Width + 1) * 4 + 3]);
        Assert.Equal(255, bitmap.Pixels[(2 * bitmap.Width + 2) * 4 + 3]);
        Assert.Equal(255, bitmap.Pixels[(5 * bitmap.Width + 5) * 4 + 3]);
        Assert.Equal(0, bitmap.Pixels[(6 * bitmap.Width + 6) * 4 + 3]);
    }

    [Fact]
    public void DpiResizeUpdatesScaleAndPhysicalFrameBuffer()
    {
        var context = new RenderContext(new Bitmap(10, 10), new Size(10, 10), 1f);

        context.Resize(new Size(12, 8), 1.5f);

        Assert.Equal(new Size(12, 8), context.CanvasSize);
        Assert.Equal(1.5f, context.DpiScale);
        Assert.Equal(18, context.GetBitmap().Width);
        Assert.Equal(12, context.GetBitmap().Height);
    }

    [Fact]
    public void DpiScaleConvertsLogicalDirtyRectsToPhysicalPixels()
    {
        IReadOnlyList<Rect>? presentedDirtyRects = null;
        var context = new RenderContext(
            new Bitmap(20, 20),
            new Size(10, 10),
            2f,
            (_, dirtyRects) => presentedDirtyRects = dirtyRects);

        context.Present([new Rect(1.25f, 2.25f, 3.5f, 4.5f)]);

        var dirtyRect = Assert.Single(presentedDirtyRects!);
        Assert.Equal(new Rect(2, 4, 8, 10), dirtyRect);
    }

    [Fact]
    public void LayersCompositeOverlappingPrimitivesWithGroupOpacityAndRestoreAfterPop()
    {
        var context = CreateContext(3, 1);
        context.Clear(Color.Transparent);

        context.PushLayer(new Rect(0, 0, 2, 1), 0.5f);
        context.FillRect(new Rect(0, 0, 2, 1), new SolidColorBrush(Color.Red));
        context.FillRect(new Rect(1, 0, 1, 1), new SolidColorBrush(Color.Red));
        context.PopLayer();
        context.FillRect(new Rect(2, 0, 1, 1), new SolidColorBrush(Color.Red));

        var pixels = context.GetBitmap().Pixels;
        Assert.InRange(pixels[3], 127, 128);
        Assert.InRange(pixels[7], 127, 128);
        Assert.Equal(255, pixels[11]);
    }

    [Fact]
    public void NestedLayersCompositeEachGroupOnce()
    {
        var context = CreateContext(1, 1);
        context.Clear(Color.Transparent);

        context.PushLayer(new Rect(0, 0, 1, 1), 0.5f);
        context.PushLayer(new Rect(0, 0, 1, 1), 0.5f);
        context.FillRect(new Rect(0, 0, 1, 1), new SolidColorBrush(Color.Red));
        context.PopLayer();
        context.PopLayer();

        Assert.InRange(context.GetBitmap().Pixels[3], 63, 64);
    }

    [Fact]
    public void LayerPreservesSemiTransparentContentColor()
    {
        var context = CreateContext(1, 1);
        context.Clear(Color.Transparent);

        context.PushLayer(new Rect(0, 0, 1, 1), 0.5f);
        context.FillRect(
            new Rect(0, 0, 1, 1),
            new SolidColorBrush(Color.FromRgba(200, 100, 50, 128)));
        context.PopLayer();

        var pixel = context.GetBitmap().GetPixel(0, 0);
        Assert.InRange(pixel[3], 63, 64);
        Assert.InRange(pixel[2], 198, 202);
        Assert.InRange(pixel[1], 98, 102);
        Assert.InRange(pixel[0], 47, 52);
    }

    [Fact]
    public void LayerClipsDrawingToItsBounds()
    {
        var context = CreateContext(3, 1);
        context.Clear(Color.Blue);

        context.PushLayer(new Rect(1, 0, 1, 1), 0.5f);
        context.FillRect(new Rect(0, 0, 3, 1), new SolidColorBrush(Color.Red));
        context.PopLayer();

        Assert.Equal([255, 0, 0, 255], context.GetBitmap().GetPixel(0, 0).ToArray());
        Assert.Equal([255, 0, 0, 255], context.GetBitmap().GetPixel(2, 0).ToArray());
        var center = context.GetBitmap().GetPixel(1, 0);
        Assert.InRange(center[2], 127, 128);
        Assert.Equal(0, center[1]);
        Assert.InRange(center[0], 127, 128);
        Assert.Equal(255, center[3]);
    }

    [Fact]
    public void LayerBoundsScaleToPhysicalPixels()
    {
        var context = new RenderContext(new Bitmap(4, 2), new Size(2, 1), 2f);
        context.Clear(Color.Transparent);

        context.PushLayer(new Rect(0.5f, 0, 0.5f, 1), 0.5f);
        context.FillRect(new Rect(0, 0, 2, 1), new SolidColorBrush(Color.Red));
        context.PopLayer();

        var pixels = context.GetBitmap().Pixels;
        Assert.Equal(0, pixels[3]);
        Assert.InRange(pixels[7], 127, 128);
        Assert.Equal(0, pixels[11]);
        Assert.Equal(0, pixels[15]);
    }

    [Fact]
    public void ClearInsideLayerOnlyClearsLayerBounds()
    {
        var context = CreateContext(3, 1);
        context.Clear(Color.Blue);

        context.PushLayer(new Rect(1, 0, 1, 1), 1f);
        context.Clear(Color.Red);
        context.PopLayer();

        Assert.Equal([255, 0, 0, 255], context.GetBitmap().GetPixel(0, 0).ToArray());
        Assert.Equal([0, 0, 255, 255], context.GetBitmap().GetPixel(1, 0).ToArray());
        Assert.Equal([255, 0, 0, 255], context.GetBitmap().GetPixel(2, 0).ToArray());
    }

    [Fact]
    public void LayerBuffersAreReusedWithinBoundedContextPool()
    {
        using var context = CreateContext(64, 64);
        context.Clear(Color.White);

        context.PushLayer(new Rect(0, 0, 32, 32), 0.5f);
        context.FillRect(new Rect(0, 0, 32, 32), new SolidColorBrush(Color.Red));
        context.PopLayer();
        var allocations = context.LayerBufferAllocationCount;

        context.PushLayer(new Rect(0, 0, 32, 32), 0.5f);
        context.FillRect(new Rect(0, 0, 32, 32), new SolidColorBrush(Color.Blue));
        context.PopLayer();

        Assert.Equal(1, allocations);
        Assert.Equal(allocations, context.LayerBufferAllocationCount);
        Assert.Equal(1, context.LayerBufferReuseCount);
        Assert.Equal(1, context.RetainedLayerBufferCount);
        Assert.InRange(context.RetainedLayerBufferBytes, 1, LayerBufferPool.MaxRetainedBytes);
    }

    [Fact]
    public void LayerBufferPoolEnforcesBucketAndByteBounds()
    {
        var pool = new LayerBufferPool();
        var buffers = Enumerable.Range(0, 8)
            .Select(_ => pool.Rent(LayerBufferPool.MaxBufferBytes))
            .ToArray();

        foreach (var buffer in buffers) pool.Return(buffer);

        Assert.Equal(LayerBufferPool.MaxBuffersPerBucket, pool.RetainedBufferCount);
        Assert.True(pool.RetainedBytes <= LayerBufferPool.MaxRetainedBytes);
    }

    [Fact]
    public void ResizeWithActiveLayerRestoresBackgroundBeforeResettingState()
    {
        using var context = CreateContext(2, 1);
        context.Clear(Color.Blue);
        context.PushLayer(new Rect(0, 0, 1, 1), 0.5f);
        context.FillRect(new Rect(0, 0, 1, 1), new SolidColorBrush(Color.Red));

        context.Resize(new Size(2, 1));

        Assert.Equal([255, 0, 0, 255], context.GetBitmap().GetPixel(0, 0).ToArray());
        Assert.Equal(1, context.RetainedLayerBufferCount);
    }

    // ── 纯色叶子不透明度快速路径（ISolidLeafOpacityRenderer）──

    private static RenderContext CreateContext(int w, int h, float dpiScale)
        => new(new Bitmap(w, h), new Size(w / dpiScale, h / dpiScale), dpiScale);

    /// <summary>模拟 DisplayNode 消费方式：先尝试叶子快速路径，未处理则回退到 PushLayer 组。</summary>
    private static void DrawSolidLeafWithFastPath(
        RenderContext context,
        Rect rect,
        Color color,
        float opacity,
        Rect layerBounds,
        Matrix3x2? transform = null)
    {
        if (opacity < 1f)
        {
            if (transform.HasValue) context.PushTransform(transform.Value);
            var filled = ((ISolidLeafOpacityRenderer)context).TryFillSolidLeafOpacity(rect, color, opacity);
            if (transform.HasValue) context.PopTransform();
            if (filled) return;
        }
        DrawSolidLeafGroupReference(context, rect, color, opacity, layerBounds, transform);
    }

    /// <summary>强制 PushLayer 组参考路径：叶子快速路径必须与之逐像素一致。</summary>
    private static void DrawSolidLeafGroupReference(
        RenderContext context,
        Rect rect,
        Color color,
        float opacity,
        Rect layerBounds,
        Matrix3x2? transform = null)
    {
        if (opacity < 1f) context.PushLayer(layerBounds, opacity);
        if (transform.HasValue) context.PushTransform(transform.Value);
        context.FillRect(rect, new SolidColorBrush(color));
        if (transform.HasValue) context.PopTransform();
        if (opacity < 1f) context.PopLayer();
    }

    private static void AssertSolidLeafMatchesGroup(
        int width,
        int height,
        Color background,
        Rect rect,
        Color color,
        float opacity,
        Rect layerBounds,
        Matrix3x2? transform = null,
        float dpiScale = 1f,
        Action<RenderContext>? before = null,
        Action<RenderContext>? after = null,
        Action<Bitmap, Bitmap>? verify = null)
    {
        using var fast = CreateContext(width, height, dpiScale);
        fast.Clear(background);
        before?.Invoke(fast);
        DrawSolidLeafWithFastPath(fast, rect, color, opacity, layerBounds, transform);
        after?.Invoke(fast);

        using var reference = CreateContext(width, height, dpiScale);
        reference.Clear(background);
        before?.Invoke(reference);
        DrawSolidLeafGroupReference(reference, rect, color, opacity, layerBounds, transform);
        after?.Invoke(reference);

        AssertBitmapEqual(reference.GetBitmap(), fast.GetBitmap());
        verify?.Invoke(fast.GetBitmap(), reference.GetBitmap());
    }

    [Fact]
    public void SolidLeafOpacityFastPathMatchesGroupOnOpaqueBackground()
    {
        AssertSolidLeafMatchesGroup(
            64, 48, Color.FromRgb(40, 80, 120),
            new Rect(15, 11, 34, 22), Color.FromRgba(200, 60, 30, 255), 0.6f,
            new Rect(10, 6, 54, 32),
            verify: (fast, reference) =>
            {
                // a' = Round(255×0.6) = 153，组合成恒为整数 → BGRA [66, 68, 136, 255]。
                Assert.Equal([66, 68, 136, 255], fast.GetPixel(30, 20).ToArray());
                Assert.Equal([66, 68, 136, 255], reference.GetPixel(30, 20).ToArray());
            });
    }

    [Fact]
    public void SolidLeafOpacityMatchesGroupForEdgeInteriorAndExteriorPixels()
    {
        AssertSolidLeafMatchesGroup(
            48, 40, Color.FromRgb(90, 140, 200),
            new Rect(13, 9, 21, 17), Color.FromRgba(20, 220, 120, 255), 0.75f,
            new Rect(8, 4, 31, 27),
            verify: (fast, reference) =>
            {
                // a' = Round(255×0.75) = 191 → 内部与四角内侧像素 BGRA [140, 199, 37, 255]。
                Assert.Equal([140, 199, 37, 255], fast.GetPixel(13, 9).ToArray());
                Assert.Equal([140, 199, 37, 255], fast.GetPixel(33, 25).ToArray());
                Assert.Equal([140, 199, 37, 255], reference.GetPixel(22, 17).ToArray());
                // 矩形外侧保持背景 BGRA [200, 140, 90, 255]。
                Assert.Equal([200, 140, 90, 255], fast.GetPixel(12, 9).ToArray());
                Assert.Equal([200, 140, 90, 255], fast.GetPixel(34, 9).ToArray());
                Assert.Equal([200, 140, 90, 255], fast.GetPixel(13, 26).ToArray());
            });
    }

    [Theory]
    [InlineData(1)]
    [InlineData(64)]
    [InlineData(128)]
    [InlineData(200)]
    [InlineData(254)]
    public void SolidLeafOpacityMatchesGroupAcrossColorAlphaBoundaries(int alpha)
    {
        AssertSolidLeafMatchesGroup(
            40, 32, Color.FromRgb(150, 150, 150),
            new Rect(6, 5, 24, 18), Color.FromRgba(180, 90, 40, (byte)alpha), 0.5f,
            new Rect(2, 2, 34, 26));
    }

    [Fact]
    public void SolidLeafOpacityUsesGroupTruncationArithmeticNotRoundedBlend()
    {
        // a' = Round(200×0.5) = 100，不透明底 (150,150,150)：
        // 组合成的截断除法 → BGRA [106, 126, 161, 255]；若误用 BlendRect 的 +127 舍入会得到 [107, 126, 162, 255]。
        AssertSolidLeafMatchesGroup(
            40, 32, Color.FromRgb(150, 150, 150),
            new Rect(6, 5, 24, 18), Color.FromRgba(180, 90, 40, 200), 0.5f,
            new Rect(2, 2, 34, 26),
            verify: (fast, reference) =>
            {
                Assert.Equal([106, 126, 161, 255], fast.GetPixel(18, 14).ToArray());
                Assert.Equal([106, 126, 161, 255], reference.GetPixel(18, 14).ToArray());
            });
    }

    [Fact]
    public void ZeroOpacitySolidLeafMatchesGroupWithoutChangingPixels()
    {
        AssertSolidLeafMatchesGroup(
            24, 16, Color.FromRgb(200, 30, 90),
            new Rect(4, 3, 14, 10), Color.FromRgba(255, 255, 0, 255), 0f,
            new Rect(0, 0, 24, 16),
            verify: (fast, _) =>
            {
                Assert.Equal([90, 30, 200, 255], fast.GetPixel(10, 8).ToArray());
            });
    }

    [Fact]
    public void RotatedSolidLeafFallsBackToGroupSilhouettePixels()
    {
        // 旋转 30°：累计变换非轴对齐 → 回退组路径；半覆盖边缘像素与图层路径逐像素一致。
        AssertSolidLeafMatchesGroup(
            44, 28, Color.White,
            new Rect(10, 8, 24, 12), Color.FromRgba(220, 40, 40, 255), 0.6f,
            new Rect(6, 1, 32, 26),
            transform: Matrix3x2.CreateRotation(MathF.PI / 6, new Vector2(22, 14)),
            verify: (fast, _) =>
            {
                // 旋转外接角仍是背景：结果来自旋转轮廓而非轴对齐包围盒。
                Assert.Equal([255, 255, 255, 255], fast.GetPixel(7, 2).ToArray());
                // 旋转中心混合结果 a' = 153 → BGRA [126, 126, 234, 255]。
                Assert.Equal([126, 126, 234, 255], fast.GetPixel(22, 14).ToArray());
            });
    }

    [Fact]
    public void FractionalTranslatedSolidLeafFallsBackToGroupPixels()
    {
        AssertSolidLeafMatchesGroup(
            48, 36, Color.FromRgb(20, 20, 20),
            new Rect(4, 4, 20, 10), Color.FromRgba(250, 180, 30, 255), 0.55f,
            new Rect(0, 0, 48, 36),
            transform: Matrix3x2.CreateTranslation(10.5f, 6.25f));
    }

    [Fact]
    public void TranslatedSolidLeafFastPathMatchesGroupPixels()
    {
        // 平移 (7,3) 后设备矩形 (12,8,30,17) 像素对齐：快速路径与组逐像素一致。
        AssertSolidLeafMatchesGroup(
            48, 36, Color.FromRgb(200, 200, 200),
            new Rect(5, 5, 18, 9), Color.FromRgba(120, 200, 30, 255), 0.4f,
            new Rect(0, 0, 48, 36),
            transform: Matrix3x2.CreateTranslation(7f, 3f),
            verify: (fast, reference) =>
            {
                // a' = Round(255×0.4) = 102 → BGRA [132, 200, 168, 255]。
                Assert.Equal([132, 200, 168, 255], fast.GetPixel(20, 12).ToArray());
                Assert.Equal([132, 200, 168, 255], reference.GetPixel(20, 12).ToArray());
            });
    }

    [Fact]
    public void FractionalScaledSolidLeafFallsBackToGroupPixels()
    {
        // 缩放 1.5 后设备矩形 (4.5,4.5,27,15) 非像素对齐 → 回退组路径。
        AssertSolidLeafMatchesGroup(
            48, 32, Color.FromRgb(60, 60, 60),
            new Rect(3, 3, 15, 7), Color.FromRgba(90, 160, 250, 255), 0.45f,
            new Rect(0, 0, 48, 32),
            transform: Matrix3x2.CreateScale(1.5f));
    }

    [Fact]
    public void NestedOpacityLeafFallsBackToNestedGroupPixels()
    {
        // 环境外层图层中快速路径必须拒绝，嵌套组各自量化一次：
        // 内层 Round(255×0.5)=128，外层 Round(128×0.7)=90，覆盖蓝色背景。
        AssertSolidLeafMatchesGroup(
            24, 24, Color.FromRgb(0, 0, 255),
            new Rect(4, 4, 16, 16), Color.FromRgba(255, 0, 0, 255), 0.5f,
            new Rect(0, 0, 24, 24),
            before: context => context.PushLayer(new Rect(0, 0, 24, 24), 0.7f),
            after: context => context.PopLayer(),
            verify: (fast, reference) =>
            {
                Assert.Equal([165, 0, 90, 255], fast.GetPixel(12, 12).ToArray());
                Assert.Equal([165, 0, 90, 255], reference.GetPixel(12, 12).ToArray());
            });
    }

    [Fact]
    public void OverlappingSemiTransparentLeavesMatchLayerPixels()
    {
        const int width = 32, height = 24;
        var bounds = new Rect(0, 0, width, height);
        var firstRect = new Rect(4, 4, 16, 12);
        var firstColor = Color.FromRgba(255, 40, 40, 128);
        var secondRect = new Rect(12, 8, 16, 12);
        var secondColor = Color.FromRgba(40, 40, 255, 128);

        using var fast = CreateContext(width, height);
        DrawSolidLeafWithFastPath(fast, firstRect, firstColor, 0.5f, bounds);
        DrawSolidLeafWithFastPath(fast, secondRect, secondColor, 0.5f, bounds);

        using var reference = CreateContext(width, height);
        DrawSolidLeafGroupReference(reference, firstRect, firstColor, 0.5f, bounds);
        DrawSolidLeafGroupReference(reference, secondRect, secondColor, 0.5f, bounds);

        AssertBitmapEqual(reference.GetBitmap(), fast.GetBitmap());
    }

    [Fact]
    public void SolidLeafOpacityMatchesGroupOnTranslucentAndTransparentDestinations()
    {
        // 左半预置 dstA=128 的半透明目标，右半保持 dstA=0：
        // dstA=0 直接写 (B,G,R,alpha)，dstA=128 按未量化 alpha 归一化 RGB，最终 alpha 舍入——两者都必须与 PushLayer 组逐字节一致。
        AssertSolidLeafMatchesGroup(
            32, 20, Color.Transparent,
            new Rect(4, 4, 24, 12), Color.FromRgba(255, 40, 40, 255), 0.5f,
            new Rect(0, 0, 32, 20),
            before: context => context.FillRect(
                new Rect(0, 0, 16, 20), new SolidColorBrush(Color.FromRgba(30, 90, 200, 128))),
            verify: (fast, _) =>
            {
                // dstA=0 区域：直接写原色，a' = Round(255×0.5) = 128。
                Assert.Equal([40, 40, 255, 128], fast.GetPixel(24, 10).ToArray());
                // dstA=128 区域：outA = Round(128 + 128×127/255) = Round(191.749...) = 192。
                Assert.Equal(192, fast.GetPixel(8, 10)[3]);
            });
    }

    [Fact]
    public void SolidLeafFastPathAtQuantizedFullAlphaOverwritesMixedDestinationAlphas()
    {
        // Round(255×0.999) = 255 → 输出与目标无关：dstA=0/1/127/254/255 的全部像素
        // 都必须得到同一 (B,G,R,255) 字节（packed 覆写分支）。
        const int width = 10, height = 5;
        var bmp = new Bitmap(width, height);
        using var context = new RenderContext(bmp, 1f);
        context.Clear(Color.Transparent);
        var destinationAlphas = new byte[] { 0, 1, 127, 254, 255 };
        for (var stripe = 0; stripe < destinationAlphas.Length; stripe++)
        {
            for (var y = 0; y < height; y++)
            {
                var offset = y * bmp.Stride + stripe * 2 * 4;
                bmp.Pixels[offset] = (byte)(11 + stripe * 29);     // B
                bmp.Pixels[offset + 1] = (byte)(13 + stripe * 23); // G
                bmp.Pixels[offset + 2] = (byte)(17 + stripe * 19); // R
                bmp.Pixels[offset + 3] = destinationAlphas[stripe];
            }
        }

        Assert.True(((ISolidLeafOpacityRenderer)context).TryFillSolidLeafOpacity(
            new Rect(0, 0, width, height), Color.FromRgba(200, 60, 30, 255), 0.999f));

        var bitmap = context.GetBitmap();
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var pixel = bitmap.GetPixel(x, y);
            Assert.True(
                pixel[0] == 30 && pixel[1] == 60 && pixel[2] == 200 && pixel[3] == 255,
                $"({x},{y}) expected overwrite [30,60,200,255] but was [{pixel[0]},{pixel[1]},{pixel[2]},{pixel[3]}]");
        }
    }

    /// <summary>
    /// 旋转矩形覆盖率的规格参照：每像素 2×2 亚采样（+0.25/+0.75），半开边界
    /// [left,right)×[top,bottom)，A=255 时 covered>0 的像素 alpha = (255×covered+2)/4。
    /// 逐像素断言可捕获内部区间快速路径对边界像素的任何误判。
    /// </summary>
    private static void AssertBitmapMatchesTwoByTwoSampleSpec(
        Bitmap bitmap, Matrix3x2 transform, Rect logicalRect)
    {
        Matrix3x2.Invert(transform, out var inverse);
        var left = logicalRect.Left;
        var top = logicalRect.Top;
        var right = logicalRect.Right;
        var bottom = logicalRect.Bottom;
        for (var y = 0; y < bitmap.Height; y++)
        {
            for (var x = 0; x < bitmap.Width; x++)
            {
                var covered = 0;
                for (var sy = 0; sy < 2; sy++)
                {
                    var sampleY = y + (sy == 0 ? 0.25f : 0.75f);
                    var rowX21 = sampleY * inverse.M21;
                    var rowY22 = sampleY * inverse.M22;
                    for (var sx = 0; sx < 2; sx++)
                    {
                        var sampleX = x + (sx == 0 ? 0.25f : 0.75f);
                        var logicalX = sampleX * inverse.M11 + rowX21 + inverse.M31;
                        var logicalY = sampleX * inverse.M12 + rowY22 + inverse.M32;
                        if (logicalX >= left && logicalX < right && logicalY >= top && logicalY < bottom) covered++;
                    }
                }
                var expectedAlpha = covered == 0 ? (byte)0 : (byte)((255 * covered + 2) / 4);
                var actualAlpha = bitmap.GetPixel(x, y)[3];
                Assert.True(actualAlpha == expectedAlpha,
                    $"({x},{y}) expected coverage {covered} (A={expectedAlpha}) but was A={actualAlpha}");
            }
        }
    }

    [Theory]
    [InlineData(17f)]
    [InlineData(33f)]
    [InlineData(60f)]
    [InlineData(200f)]
    [InlineData(331f)]
    public void RotatedSolidRectCoverageMatchesTwoByTwoSampleSpec(float angleDegrees)
    {
        const int width = 60, height = 60;
        using var context = CreateContext(width, height);
        context.Clear(Color.Transparent);
        var rotation = Matrix3x2.CreateRotation(angleDegrees * MathF.PI / 180f, new Vector2(30, 30));
        var rect = new Rect(18.5f, 23.25f, 23.5f, 14.75f);
        context.PushTransform(rotation);
        context.FillRect(rect, new SolidColorBrush(Color.FromRgba(10, 200, 90, 255)));
        context.PopTransform();

        AssertBitmapMatchesTwoByTwoSampleSpec(context.GetBitmap(), rotation, rect);
    }

    [Fact]
    public void RotatedSolidSpanMatchesPixelBlendingWithFractionalClipAndMixedDestinationAlpha()
    {
        static void Draw(RenderContext context, bool forcePixelClip)
        {
            context.Clear(Color.FromRgba(13, 120, 65, 91));
            context.FillRect(new Rect(24, 0, 40, 48), new SolidColorBrush(Color.Blue));
            context.PushClip(new Rect(1.75f, 2.75f, 59, 42));
            if (forcePixelClip) context.PushClip(new RoundedRectGeometry(new Rect(-10, -10, 90, 70), 2, 2));
            context.PushTransform(Matrix3x2.CreateRotation(.24f, new Vector2(32, 24)));
            context.FillRect(new Rect(3, 4, 55, 36), new SolidColorBrush(Color.FromRgba(180, 61, 77, 129)));
            context.PopTransform();
            if (forcePixelClip) context.PopClip();
            context.PopClip();
        }

        using var fast = CreateContext(64, 48);
        using var reference = CreateContext(64, 48);
        Draw(fast, false);
        Draw(reference, true);
        Assert.Equal(reference.GetBitmap().Pixels, fast.GetBitmap().Pixels);
    }

    [Fact]
    public void RotatedRightAngleCoveragePreservesHalfOpenEdgesOnExactSampleGrid()
    {
        // 逆矩阵 m11 恰为 0（X 约束退化为常量检查），且矩形边缘恰好落在采样坐标上：
        // 左/上闭（>=）与右/下开（<）的半开语义必须精确保留。
        // 中心 (36,20) 时右缘 31.75（开）的落点 dx=4.25 在画布内。
        const int width = 40, height = 40;
        using var context = CreateContext(width, height);
        context.Clear(Color.Transparent);
        var rotation = new Matrix3x2(0, 1, -1, 0, 36, 20);
        var rect = new Rect(8.25f, 8.25f, 23.5f, 23.5f);
        context.PushTransform(rotation);
        context.FillRect(rect, new SolidColorBrush(Color.FromRgba(10, 200, 90, 255)));
        context.PopTransform();

        AssertBitmapMatchesTwoByTwoSampleSpec(context.GetBitmap(), rotation, rect);
        // 像素 (4,28)：采样 (4.25,28.25) 的 X 落在左缘 8.25（>= 成立）但 Y 落在右缘 31.75
        // （< 不成立）→ 不计入；(4.75,*) 两个采样全在内部 → covered=2；若误用闭边界会得到 3。
        Assert.Equal(128, context.GetBitmap().GetPixel(4, 28)[3]);
        Assert.Equal(255, context.GetBitmap().GetPixel(20, 32)[3]);
    }

    [Fact]
    public void GeometryClippedSolidLeafFallsBackToGroupPixels()
    {
        AssertSolidLeafMatchesGroup(
            40, 40, Color.Black,
            new Rect(0, 0, 20, 20), Color.FromRgba(255, 60, 60, 255), 0.6f,
            new Rect(0, 0, 20, 20),
            before: context => context.PushClip(new RoundedRectGeometry(new Rect(0, 0, 20, 20), 8, 8)),
            after: context => context.PopClip(),
            verify: (fast, _) =>
            {
                // 圆角外侧保持背景，内部混合 a' = 153 → BGRA [36, 36, 153, 255]。
                Assert.Equal([0, 0, 0, 255], fast.GetPixel(0, 0).ToArray());
                Assert.Equal([36, 36, 153, 255], fast.GetPixel(10, 10).ToArray());
            });
    }

    [Fact]
    public void RectClippedSolidLeafFastPathMatchesGroupPixels()
    {
        // 像素对齐矩形裁剪不产生部分覆盖：快速路径保留并与组逐像素一致。
        AssertSolidLeafMatchesGroup(
            40, 32, Color.FromRgb(10, 10, 10),
            new Rect(4, 4, 28, 20), Color.FromRgba(240, 130, 20, 255), 0.5f,
            new Rect(0, 0, 40, 32),
            before: context => context.PushClip(new Rect(10, 6, 12, 22)),
            after: context => context.PopClip(),
            verify: (fast, reference) =>
            {
                Assert.Equal([15, 70, 125, 255], fast.GetPixel(15, 10).ToArray());
                Assert.Equal([15, 70, 125, 255], reference.GetPixel(15, 10).ToArray());
                // 裁剪区外保持背景。
                Assert.Equal([10, 10, 10, 255], fast.GetPixel(5, 5).ToArray());
            });
    }

    [Fact]
    public void HighDpiPixelAlignedSolidLeafMatchesGroupPixels()
    {
        // 逻辑 (5,5,10,6) × DPI 2 → 物理 (10,10,20,12) 像素对齐：走快速路径。
        AssertSolidLeafMatchesGroup(
            40, 32, Color.FromRgb(80, 30, 160),
            new Rect(5, 5, 10, 6), Color.FromRgba(255, 200, 0, 255), 0.7f,
            new Rect(0, 0, 20, 16), dpiScale: 2f,
            verify: (fast, reference) =>
            {
                // a' = Round(255×0.7) = 178 → BGRA [48, 148, 202, 255]。
                Assert.Equal([48, 148, 202, 255], fast.GetPixel(14, 12).ToArray());
                Assert.Equal([48, 148, 202, 255], reference.GetPixel(14, 12).ToArray());
            });
    }

    [Fact]
    public void HighDpiFractionalSolidLeafFallsBackToGroupPixels()
    {
        // 逻辑 (10,10,80,50) × DPI 1.25 → 物理 (12.5,12.5,…) 非对齐：回退组路径。
        AssertSolidLeafMatchesGroup(
            200, 160, Color.FromRgb(24, 24, 24),
            new Rect(10, 10, 80, 50), Color.FromRgba(200, 100, 150, 255), 0.5f,
            new Rect(0, 0, 160, 128), dpiScale: 1.25f);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    public void SimdSolidBlendMatchesScalarReference(int width)
    {
        using var context = CreateContext(width, 1);
        var bitmap = context.GetBitmap();
        var expected = new byte[bitmap.Pixels.Length];
        for (var x = 0; x < width; x++)
        {
            var offset = x * 4;
            bitmap.Pixels[offset] = expected[offset] = (byte)(x * 17 + 3);
            bitmap.Pixels[offset + 1] = expected[offset + 1] = (byte)(x * 11 + 5);
            bitmap.Pixels[offset + 2] = expected[offset + 2] = (byte)(x * 7 + 9);
            bitmap.Pixels[offset + 3] = expected[offset + 3] = 255;
        }

        const byte alpha = 137;
        for (var offset = 0; offset < expected.Length; offset += 4)
        {
            expected[offset] = BlendOpaque(40, alpha, expected[offset]);
            expected[offset + 1] = BlendOpaque(90, alpha, expected[offset + 1]);
            expected[offset + 2] = BlendOpaque(180, alpha, expected[offset + 2]);
        }

        context.FillRect(new Rect(0, 0, width, 1), new SolidColorBrush(Color.FromRgba(180, 90, 40, alpha)));

        Assert.Equal(expected, bitmap.Pixels);
    }

    [Fact]
    public void DisplayTreeCollectTextFragmentsUsesDrawTextCommands()
    {
        var root = new View { Geometry = new Rect(0, 0, 200, 40) };
        var text = new Square.Controls.Text("AB")
        {
            FontSize = 20,
            Geometry = new Rect(10, 5, 40, 24)
        };
        root.Children.Add(text);
        var tree = new DisplayTree();

        tree.BuildFrom(root);

        var fragment = Assert.Single(tree.CollectTextFragments(root));
        var advanceA = fragment.Characters[0].Bounds.Width;
        var advanceB = fragment.Characters[1].Bounds.Width;
        Assert.Same(text, fragment.Element);
        Assert.Equal("AB", fragment.Text);
        Assert.Equal(new Rect(10, 5, advanceA + advanceB, 24), fragment.Bounds);
        Assert.Equal(2, fragment.Characters.Count);
        Assert.Equal(new Rect(10, 5, advanceA, 24), fragment.Characters[0].Bounds);
        Assert.Equal(new Rect(10 + advanceA, 5, advanceB, 24), fragment.Characters[1].Bounds);
        Assert.Equal(0, fragment.HitTestOffset(new Point(11, 10)));
        Assert.Equal(1, fragment.HitTestOffset(new Point(10 + advanceA - 1, 10)));
        Assert.Equal(2, fragment.HitTestOffset(new Point(10 + advanceA + advanceB - 1, 10)));
    }

    [Fact]
    public void DisplayTreeTextFragmentsUseRenderedGlyphAdvances()
    {
        var root = new View { Geometry = new Rect(0, 0, 200, 40) };
        var text = new Square.Controls.Text("Ma")
        {
            FontSize = 20,
            Geometry = new Rect(0, 0, 80, 24)
        };
        root.Children.Add(text);
        var tree = new DisplayTree();

        tree.BuildFrom(root);

        var fragment = Assert.Single(tree.CollectTextFragments(root));
        Assert.Equal(2, fragment.Characters.Count);
        var firstAdvance = TextMetrics.GetGlyphMetrics(fragment.Font, new System.Text.Rune('M')).AdvanceX;
        var secondAdvance = TextMetrics.GetGlyphMetrics(fragment.Font, new System.Text.Rune('a')).AdvanceX;
        Assert.Equal(firstAdvance, fragment.Characters[0].Bounds.Width);
        Assert.Equal(secondAdvance, fragment.Characters[1].Bounds.Width);
    }

    [Fact]
    public void DisplayTreeTextFragmentsMatchWrappedRendering()
    {
        var root = new View { Geometry = new Rect(0, 0, 80, 80) };
        var text = new Square.Controls.Text("AAAA")
        {
            FontSize = 20,
            Geometry = new Rect(2, 2, 22, 60)
        };
        root.Children.Add(text);
        var tree = new DisplayTree();

        tree.BuildFrom(root);

        var fragment = Assert.Single(tree.CollectTextFragments(root));
        var wrappedCharacter = fragment.Characters[2];
        Assert.True(wrappedCharacter.Bounds.Y > fragment.Characters[0].Bounds.Y);
        Assert.Equal(2, fragment.HitTestOffset(new Point(
            wrappedCharacter.Bounds.X + wrappedCharacter.Bounds.Width / 4f,
            wrappedCharacter.Bounds.Y + wrappedCharacter.Bounds.Height / 2f)));
        Assert.True(fragment.Bounds.Width <= text.Geometry.Width);
    }

    [Fact]
    public void DisplayTreeTextFragmentsWrapWholeWords()
    {
        var root = new View { Geometry = new Rect(0, 0, 180, 100) };
        var text = new Square.Controls.Text("alpha beta")
        {
            FontSize = 20,
            Geometry = new Rect(2, 2, 70, 80)
        };
        root.Children.Add(text);
        var tree = new DisplayTree();
        tree.BuildFrom(root);

        var fragment = Assert.Single(tree.CollectTextFragments(root));
        var betaStart = fragment.Characters.Single(character => character.StartOffset == 6);

        Assert.True(betaStart.Bounds.Y > fragment.Characters[0].Bounds.Y);
        Assert.All(fragment.Characters.Where(character => character.StartOffset >= 6),
            character => Assert.Equal(betaStart.Bounds.Y, character.Bounds.Y));
    }

    [Fact]
    public void DrawTextUsesReadableSeparatedGlyphs()
    {
        var context = CreateContext(180, 40);
        context.Clear(Color.White);
        context.DrawText(
            new TextLayout("Hello 012", new Font("Segoe UI", 20)),
            new Point(2, 2), new SolidColorBrush(Color.Black));

        var bitmap = context.GetBitmap();
        var darkPixels = 0;
        for (var i = 0; i < bitmap.Pixels.Length; i += 4)
            if (bitmap.Pixels[i] < 240 || bitmap.Pixels[i + 1] < 240 || bitmap.Pixels[i + 2] < 240)
                darkPixels++;

        Assert.True(darkPixels > 80);
    }

    [Theory]
    [InlineData("♡")]
    [InlineData("●")]
    [InlineData("○")]
    [InlineData("■")]
    [InlineData("□")]
    [InlineData("⚙")]
    [InlineData("≡")]
    [InlineData("▶")]
    [InlineData("🎵")]
    public void Win32SoftwareMeasuresAndDrawsReportedFallbackGlyphs(string text)
    {
        if (!OperatingSystem.IsWindows()) return;

        var font = Square.Text.FontManager.Instance.FromCss(null, null);
        var rune = System.Text.Rune.GetRuneAt(text, 0);
        var rasterizer = new SystemGlyphRasterizer();
        var glyph = Assert.IsType<RasterizedGlyph>(rasterizer.Rasterize(font, rune));
        Assert.Contains(glyph.Coverage, coverage => coverage > 0);
        Assert.NotEqual(rasterizer.Rasterize(font, '\ufffd')?.Coverage, glyph.Coverage);

        var layout = new TextLayout(text, font);
        Assert.Equal(glyph.AdvanceX, layout.Measure().Width);
        Assert.Equal(text.Length, Assert.Single(Assert.Single(layout.GetVisualLines()).Runes).EndOffset);

        using var context = CreateContext(64, 64);
        context.DrawText(layout, new Point(8, 8), Brush.FromColor(Color.White));
        var pixels = context.GetBitmap().Pixels;
        Assert.Contains((byte)255, pixels);
    }

    [Fact]
    public void DrawTextWrapsWhenMaxWidthIsFinite()
    {
        var context = CreateContext(80, 80);
        context.Clear(Color.White);
        context.DrawText(
            new TextLayout("AAAA", new Font("Segoe UI", 20))
            {
                MaxSize = new Size(22, 80)
            },
            new Point(2, 2), new SolidColorBrush(Color.Black));

        var bitmap = context.GetBitmap();
        var secondLineHasInk = false;
        for (var y = 25; y < bitmap.Height && !secondLineHasInk; y++)
        {
            for (var x = 0; x < bitmap.Width; x++)
            {
                var offset = (y * bitmap.Width + x) * 4;
                if (bitmap.Pixels[offset] >= 240 && bitmap.Pixels[offset + 1] >= 240 && bitmap.Pixels[offset + 2] >= 240)
                    continue;

                secondLineHasInk = true;
                break;
            }
        }

        Assert.True(secondLineHasInk);
    }

    [Theory]
    [InlineData(1f, 0.5f, 1, 0f)]
    [InlineData(1.25f, 0.25f, 0, 0f)]
    [InlineData(1.5f, 0.75f, 1, 0f)]
    [InlineData(1f, 1f, 1, 0.5f)]
    public void SmallProportionalTextKeepsItsSpacingWhenMoved(float dpi, float offset, int pixelShift, float tracking)
    {
        if (!new SystemGlyphRasterizer().IsAvailable) return;
        var layout = new TextLayout("Enter 11:11 (Wi.,!)", new Font("Segoe UI", 12)) { LetterSpacing = tracking };
        using var reference = CreateContext(256, 48, dpi);
        using var actual = CreateContext(256, 48, dpi);
        var brush = Brush.FromColor(Color.White);
        reference.DrawText(layout, new Point(4 / dpi, 4), brush);
        actual.DrawText(layout, new Point((4 + offset) / dpi, 4), brush);

        var expected = reference.GetBitmap();
        var moved = actual.GetBitmap();
        Assert.Contains((byte)255, expected.Pixels);
        for (var y = 0; y < expected.Height; y++)
        {
            var rowStart = y * expected.Stride;
            var length = (expected.Width - pixelShift) * 4;
            Assert.True(expected.Pixels.AsSpan(rowStart, length).SequenceEqual(
                moved.Pixels.AsSpan(rowStart + pixelShift * 4, length)), $"Spacing changed at row {y}.");
        }
    }

    [Theory]
    [InlineData('i', 1.5f, false)]
    [InlineData('i', 1f, true)]
    [InlineData('1', 1.25f, true)]
    [InlineData('.', 1.5f, true)]
    public void RepeatedAsciiGlyphsKeepFractionalAdvances(char character, float dpi, bool addTracking)
    {
        if (!new SystemGlyphRasterizer().IsAvailable) return;
        var font = new Font("Segoe UI", 12);
        var advance = TextLayout.MeasureRuneAdvance(new System.Text.Rune(character), font);
        var layout = new TextLayout(new string(character, 5), font);
        var step = advance * dpi;
        if (addTracking)
        {
            // Exercise a half-device-pixel advance even when the font uses integral widths.
            step = MathF.Ceiling(step) + 2.5f;
            layout.LetterSpacing = step / dpi - advance;
        }
        using var context = CreateContext(128, 40, dpi);
        context.DrawText(layout, new Point(8 / dpi, 3), Brush.FromColor(Color.White));
        var bitmap = context.GetBitmap();
        // The centroid is measured from quantized 8-bit coverage. Allow one sixteenth of
        // a device pixel for rounding while still detecting whole-pixel glyph placement.
        const double centroidTolerance = 1d / 16;
        double previousCenter = 0;
        for (var i = 0; i < layout.Text.Length; i++)
        {
            var start = (int)MathF.Floor(8 + i * step);
            var end = (int)MathF.Floor(8 + (i + 1) * step);
            var coverage = 0;
            var moment = 0;
            for (var x = start; x < end; x++)
            for (var y = 0; y < bitmap.Height; y++)
            {
                var alpha = bitmap.GetPixel(x, y)[3];
                coverage += alpha;
                moment += x * alpha;
            }
            Assert.True(coverage > 0);
            var center = (double)moment / coverage;
            if (i > 0) Assert.InRange(center - previousCenter, step - centroidTolerance, step + centroidTolerance);
            previousCenter = center;
        }
    }

    [Theory]
    [InlineData(0.25f)]
    [InlineData(0.5f)]
    [InlineData(0.75f)]
    public void FractionalGlyphOriginPreservesStrokeBrightness(float pixelShift)
    {
        if (!new SystemGlyphRasterizer().IsAvailable) return;
        const float dpi = 1.5f;
        var layout = new TextLayout(OperatingSystem.IsWindows() ? "绵" : "H", new Font("Segoe UI", 21));
        var background = Color.FromRgb(16, 35, 28);
        var foreground = Color.FromRgb(153, 178, 174);
        var brush = Brush.FromColor(foreground);
        using var aligned = CreateContext(64, 64, dpi);
        using var shifted = CreateContext(64, 64, dpi);
        aligned.Clear(background);
        shifted.Clear(background);
        aligned.DrawText(layout, new Point(4, 4), brush);
        shifted.DrawText(layout, new Point(4 + pixelShift / dpi, 4), brush);

        var reference = aligned.GetBitmap();
        var actual = shifted.GetBitmap();
        var solidPixels = 0;
        for (var y = 0; y < actual.Height; y++)
        for (var x = 1; x < actual.Width; x++)
        {
            var left = reference.GetPixel(x - 1, y)[2];
            var right = reference.GetPixel(x, y)[2];
            var red = actual.GetPixel(x, y)[2];
            if (left == foreground.R && right == foreground.R)
            {
                solidPixels++;
                Assert.Equal(foreground.R, red);
            }
            else
            {
                var expected = (int)MathF.Round(left * pixelShift + right * (1 - pixelShift));
                Assert.InRange((int)red, expected - 1, expected + 1);
            }
        }
        Assert.True(solidPixels > 0);
    }

    [Fact]
    public void HighDpiNegativeLetterSpacingDoesNotWrapFittingText()
    {
        if (!new SystemGlyphRasterizer().IsAvailable) return;
        var layout = new TextLayout("Tap the button", new Font("Segoe UI", 14))
        {
            LetterSpacing = -0.5f,
            Alignment = TextAlignment.Center
        };
        layout.MaxSize = layout.Measure();
        Assert.Single(layout.GetVisualLines());
        using var actual = new RenderContext(new Bitmap(1050, 252), new Size(400, 96), 2.625f);
        using var expected = new RenderContext(new Bitmap(1050, 252), new Size(400, 96), 2.625f);
        actual.Clear(Color.White);
        expected.Clear(Color.White);

        actual.DrawText(layout, new Point(4, 4), Brush.FromColor(Color.Black));
        layout.WhiteSpace = TextWhiteSpaceMode.Nowrap;
        expected.DrawText(layout, new Point(4, 4), Brush.FromColor(Color.Black));

        Assert.Equal(expected.GetBitmap().Pixels, actual.GetBitmap().Pixels);
    }

    [Fact]
    public void HighDpiWordSpacingWrapsAtLogicalWidth()
    {
        if (!new SystemGlyphRasterizer().IsAvailable) return;
        var layout = new TextLayout("MMMM MMMM", new Font("Segoe UI", 20))
        {
            WordSpacing = 8,
            Alignment = TextAlignment.Right
        };
        layout.MaxSize = new Size(layout.Measure().Width - 1, 80);
        Assert.Equal(2, layout.GetVisualLines().Count);
        using var actual = new RenderContext(new Bitmap(1050, 252), new Size(400, 96), 2.625f);
        using var expected = new RenderContext(new Bitmap(1050, 252), new Size(400, 96), 2.625f);
        actual.Clear(Color.White);
        expected.Clear(Color.White);

        actual.DrawText(layout, new Point(4, 4), Brush.FromColor(Color.Black));
        layout.Text = "MMMM \nMMMM";
        layout.WhiteSpace = TextWhiteSpaceMode.Pre;
        expected.DrawText(layout, new Point(4, 4), Brush.FromColor(Color.Black));

        Assert.Equal(expected.GetBitmap().Pixels, actual.GetBitmap().Pixels);
    }

    [Fact]
    public void FallbackGlyphsAreNotHorizontallyMirrored()
    {
        Assert.True(RenderContext.IsFallbackGlyphPixelSet('C', 2, 0));
        Assert.False(RenderContext.IsFallbackGlyphPixelSet('C', 2, 4));
        Assert.True(RenderContext.IsFallbackGlyphPixelSet('L', 3, 0));
        Assert.False(RenderContext.IsFallbackGlyphPixelSet('L', 3, 4));
    }

    [Fact]
    public void SystemRasterizerDistinguishesLowercaseAndDigits()
    {
        var rasterizer = new SystemGlyphRasterizer();
        if (!rasterizer.IsAvailable) return;
        var font = new Font("Segoe UI", 20);

        var upper = Assert.IsType<RasterizedGlyph>(rasterizer.Rasterize(font, 'H'));
        var lower = Assert.IsType<RasterizedGlyph>(rasterizer.Rasterize(font, 'e'));
        var digit = Assert.IsType<RasterizedGlyph>(rasterizer.Rasterize(font, '0'));

        Assert.Contains(upper.Coverage, value => value > 0);
        Assert.Contains(lower.Coverage, value => value > 0);
        Assert.Contains(digit.Coverage, value => value > 0);
        Assert.False(upper.Coverage.SequenceEqual(lower.Coverage));
        Assert.False(lower.Coverage.SequenceEqual(digit.Coverage));
    }

    [Fact]
    public void TextLayoutUsesTheSameAdvancesAsSystemTextRendering()
    {
        var rasterizer = new SystemGlyphRasterizer();
        if (!rasterizer.IsAvailable) return;
        var font = new Font("Segoe UI", 20);
        const string text = "Wide 10";
        var expected = text.Sum(character => rasterizer.Rasterize(font, character)?.AdvanceX ?? 0);
        var layout = new TextLayout(text, font);

        Assert.Equal(expected, layout.Measure().Width, 4);
        Assert.Equal(expected, layout.MeasureOffset(text.Length), 4);
        Assert.Equal(text.Length, layout.HitTestOffset(expected));
    }

    [Fact]
    public void TextAlignmentOffsetsEachLineWithinFiniteWidth()
    {
        var font = new Font("Segoe UI", 16);
        var layout = new TextLayout("Align", font)
        {
            MaxSize = new Size(160, 40),
            Alignment = TextAlignment.Right
        };
        var context = CreateContext(160, 40);
        context.Clear(Color.White);

        context.DrawText(layout, Point.Zero, Brush.FromColor(Color.Black));

        var bitmap = context.GetBitmap();
        var firstInkX = bitmap.Width;
        for (var y = 0; y < bitmap.Height; y++)
        {
            for (var x = 0; x < bitmap.Width; x++)
            {
                var pixel = bitmap.GetPixel(x, y);
                if (pixel[0] >= 240 && pixel[1] >= 240 && pixel[2] >= 240) continue;
                firstInkX = Math.Min(firstInkX, x);
            }
        }
        Assert.True(firstInkX > 80, $"Expected right-aligned ink, first ink x was {firstInkX}.");
    }

    [Fact]
    public void SystemRasterizerSupportsChineseAndJapaneseGlyphs()
    {
        var rasterizer = new SystemGlyphRasterizer();
        if (!rasterizer.IsAvailable) return;
        var font = new Font("Segoe UI", 20);

        var chinese = Assert.IsType<RasterizedGlyph>(rasterizer.Rasterize(font, '中'));
        var hiragana = Assert.IsType<RasterizedGlyph>(rasterizer.Rasterize(font, 'あ'));
        var katakana = Assert.IsType<RasterizedGlyph>(rasterizer.Rasterize(font, 'ア'));

        Assert.Contains(chinese.Coverage, value => value > 0);
        Assert.Contains(hiragana.Coverage, value => value > 0);
        Assert.Contains(katakana.Coverage, value => value > 0);
    }

    [Fact]
    public void SmallCjkTextKeepsATrailingGapBesideGridFitInk()
    {
        var rasterizer = new SystemGlyphRasterizer();
        if (!rasterizer.IsAvailable) return;
        var small = new Font("Segoe UI", 11);
        var han = new System.Text.Rune('偏');
        var glyph = Assert.IsType<RasterizedGlyph>(rasterizer.Rasterize(small, '偏'));
        var inkRight = glyph.OffsetX + glyph.Width;
        var advance = TextLayout.MeasureRuneAdvance(han, small);

        Assert.Equal(TextMetrics.GetGlyphMetrics(small, han).AdvanceX + 0.5f, advance, 3);
        Assert.True(advance - inkRight >= 0.5f - 0.001f,
            $"Expected a trailing gap between small CJK glyphs, advance={advance}, ink right edge={inkRight}.");

        var large = new Font("Segoe UI", 24);
        var wide = new System.Text.Rune('中');
        Assert.Equal(TextMetrics.GetGlyphMetrics(large, wide).AdvanceX,
            TextLayout.MeasureRuneAdvance(wide, large), 3);
    }

    [Theory]
    [InlineData("i")]
    [InlineData("W")]
    [InlineData("1")]
    [InlineData("中")]
    public void Win32AdvanceScalesLinearlyWithCssSize(string value)
    {
        if (!OperatingSystem.IsWindows()) return;
        var rasterizer = new SystemGlyphRasterizer();
        var rune = new System.Text.Rune(value[0]);
        var ratios = new List<float>();
        foreach (var size in new[] { 13f, 13.3333f, 20f })
        {
            var glyph = Assert.IsType<RasterizedGlyph>(rasterizer.Rasterize(new Font("Arial", size), rune));
            Assert.True(glyph.AdvanceX > 0f, $"advance={glyph.AdvanceX} for {value}@{size}");
            ratios.Add(glyph.AdvanceX / size);
        }

        Assert.Equal(ratios[0], ratios[1], 5);
        Assert.Equal(ratios[0], ratios[2], 5);
    }

    [Fact]
    public void ArialCapitalDKeepsBothCurvesAtTheDefaultInputSize()
    {
        if (!OperatingSystem.IsWindows()) return;
        var rasterizer = new SystemGlyphRasterizer();
        var glyph = Assert.IsType<RasterizedGlyph>(rasterizer.Rasterize(new Font("Arial", 13.3333f), 'D'));

        // At either shoulder the curved stroke must retain ink comparable to its vertical middle.
        // Sum the right half of the row so that this is independent of the exact antialiasing pattern.
        int RightHalfInk(int y)
        {
            var ink = 0;
            for (var x = glyph.Width / 2; x < glyph.Width; x++) ink += glyph.Coverage[y * glyph.Stride + x];
            return ink;
        }

        var middle = RightHalfInk(glyph.Height / 2);
        Assert.True(middle > 0);
        Assert.True(RightHalfInk(1) >= 0.75f * middle, "The upper curve of D lost coverage.");
        Assert.True(RightHalfInk(glyph.Height - 2) >= 0.75f * middle, "The lower curve of D lost coverage.");
    }

    [Fact]
    public void Win32FontMetricsScaleWithFractionalCssSize()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.True(SystemGlyphRasterizer.TryGetWin32FontMetrics(new Font("Arial", 13f), out var whole));
        Assert.True(SystemGlyphRasterizer.TryGetWin32FontMetrics(new Font("Arial", 13.3333f), out var fractional));
        Assert.True(whole.Ascent < 0f && whole.Descent > 0f);
        Assert.True(fractional.Ascent < 0f && fractional.Descent > 0f);

        // GDI 只回整数度量时两档会得到同一个 13px 行盒，比值必然不同。
        Assert.Equal(whole.Ascent / 13f, fractional.Ascent / 13.3333f, 5);
        Assert.Equal(whole.Descent / 13f, fractional.Descent / 13.3333f, 5);

        // 墨迹包围盒必须来自 head.yMin/yMax，而不是退化的 ascent/descent。
        Assert.True(fractional.Top < fractional.Ascent, $"top={fractional.Top}, ascent={fractional.Ascent}");
        Assert.True(fractional.Bottom > fractional.Descent, $"bottom={fractional.Bottom}, descent={fractional.Descent}");
        Assert.True(fractional.Height > -fractional.Ascent + fractional.Descent,
            $"height={fractional.Height}, ascent+descent={-fractional.Ascent + fractional.Descent}");
    }

    [Fact]
    public void RasterizedGlyphVerticalOffsetsAreBaselineRelative()
    {
        var rasterizer = new SystemGlyphRasterizer();
        if (!rasterizer.IsAvailable) return;
        var font = new Font("Segoe UI", 24);

        var latin = Assert.IsType<RasterizedGlyph>(rasterizer.Rasterize(font, 'A'));
        var chinese = Assert.IsType<RasterizedGlyph>(rasterizer.Rasterize(font, '中'));

        Assert.True(latin.OffsetY < 0, $"Expected Latin top bearing above baseline, got {latin.OffsetY}.");
        Assert.True(chinese.OffsetY < 0, $"Expected CJK top bearing above baseline, got {chinese.OffsetY}.");
    }

    [Theory]
    [InlineData("双击数值重置，键盘按 Enter 重置", 12f, 1f, 30.5f)]
    [InlineData("双击数值重置，键盘按 Enter 重置", 12f, 1.5f, 31.5f)]
    [InlineData("修改立即生效，双击数值重置", 10f, 1.25f, 31.5f)]
    [InlineData("修改立即生效，双击数值重置", 10f, 1.5f, 30.5f)]
    public void HalfPixelBaselineMovesTheWholeLineTogether(string text, float size, float dpi, float baseline)
    {
        if (!new SystemGlyphRasterizer().IsAvailable) return;
        var font = new Font("Segoe UI", size);
        var layout = new TextLayout(text, font);
        var lineHeight = TextMetrics.GetLineHeight(font, layout.LineHeight) * dpi;
        var offset = TextMetrics.GetBaselineOffset(font.WithSize(size * dpi), lineHeight);
        using var actual = CreateContext(400, 64, dpi);
        using var expected = CreateContext(400, 64, dpi);
        var brush = Brush.FromColor(Color.White);
        actual.DrawText(layout, new Point(4, (baseline - offset) / dpi), brush);
        expected.DrawText(layout, new Point(4, (MathF.Round(baseline) - offset) / dpi), brush);

        var pixels = expected.GetBitmap().Pixels;
        Assert.Contains((byte)255, pixels);
        Assert.Equal(pixels, actual.GetBitmap().Pixels);
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(1.25f)]
    [InlineData(1.5f)]
    [InlineData(2f)]
    public void NormalSingleLineTextFitsItsMeasuredHeightAtDeviceScale(float dpi)
    {
        var title = new Square.Controls.Text("only my railgun");
        title.Style.CssText = "font-family: Segoe UI; font-size: 13px; white-space: nowrap; overflow: hidden;";
        var size = title.Measure(new Size(200, 44));
        title.Geometry = new Rect(8, 25, 200, size.Height);
        using var full = CreateContext(480, 128, dpi);
        using var clipped = CreateContext(480, 128, dpi);
        title.Paint(full);
        clipped.PushClip(title.Geometry);
        Render(title, clipped);
        clipped.PopClip();

        Assert.Contains(full.GetBitmap().Pixels, value => value > 0);
        Assert.Equal(full.GetBitmap().Pixels, clipped.GetBitmap().Pixels);

        title.Style.Set("line-height", "13px");
        Assert.Equal(13f, title.Measure(new Size(200, 44)).Height);
    }

    [Fact]
    public void MixedFallbackGlyphsRenderFromOneLineBaseline()
    {
        var rasterizer = new SystemGlyphRasterizer();
        if (!rasterizer.IsAvailable) return;
        var font = new Font("Segoe UI", 24);
        var latin = Assert.IsType<RasterizedGlyph>(rasterizer.Rasterize(font, 'A'));
        var chinese = Assert.IsType<RasterizedGlyph>(rasterizer.Rasterize(font, '中'));
        var origin = new Point(6, 5);
        var layout = new TextLayout("A中", font);
        var context = CreateContext(100, 50);
        context.Clear(Color.White);

        context.DrawText(layout, origin, Brush.FromColor(Color.Black));

        var baseline = (int)MathF.Round(origin.Y + TextMetrics.GetBaselineOffset(
            font, TextMetrics.GetLineHeight(font, layout.LineHeight)));
        var latinX = (int)MathF.Round(origin.X) + latin.OffsetX;
        var chineseOriginX = origin.X + TextMetrics.GetGlyphMetrics(font, new System.Text.Rune('A')).AdvanceX;
        var chineseX = (int)MathF.Round(chineseOriginX) + chinese.OffsetX;
        Assert.Equal(
            baseline + latin.OffsetY + FirstCoverageRow(latin),
            FirstInkY(context.GetBitmap(), latinX, latin.Width));
        Assert.Equal(
            baseline + chinese.OffsetY + FirstCoverageRow(chinese),
            FirstInkY(context.GetBitmap(), chineseX, chinese.Width));
    }

    [Fact]
    public void EveryM1ControlProducesVisibleOutput()
    {
        var preview = new Bitmap(2, 2);
        for (var i = 0; i < preview.Pixels.Length; i += 4)
        {
            preview.Pixels[i + 2] = 255;
            preview.Pixels[i + 3] = 255;
        }

        var view = new View();
        view.Style.Set("background", "#eeeeee");
        var controls = new Element[]
        {
            view,
            new Square.Controls.Text("Text"),
            new Button("Button"),
            new Input { Placeholder = "Input" },
            new TextArea { Placeholder = "TextArea" },
            new CheckBox { TextContent = "Check", IsChecked = true },
            new Radio { TextContent = "Radio", IsChecked = true },
            new Select { Value = "Blue", Options = ["Blue", "Green"] },
            new Square.Controls.Image { ImageContent = preview },
            new Canvas()
        };

        foreach (var control in controls)
        {
            var context = CreateContext(240, 120);
            context.Clear(Color.Transparent);
            control.Geometry = new Rect(4, 4, 220, 100);
            control.Paint(context);

            Assert.Contains(context.GetBitmap().Pixels.Where((_, index) => index % 4 == 3), alpha => alpha > 0);
        }
    }

    [Fact]
    public void CanvasAnimationFrameWaitsForHostDeadline()
    {
        using var context = CreateContext(64, 48);
        var canvas = new Canvas
        {
            Geometry = new Rect(0, 0, 64, 48),
            DrawContent = (ctx, bounds) => ctx.FillRect(bounds, new SolidColorBrush(Color.Red))
        };
        var tree = new DisplayTree();
        tree.BuildFrom(canvas);
        tree.Render(context);
        tree.CommitPresentedFrame();
        var calls = 0;
        Action<IRenderContext, Rect> draw = null!;
        draw = (ctx, bounds) =>
        {
            calls++;
            ctx.FillRect(bounds, new SolidColorBrush(Color.Blue));
            canvas.RequestAnimationFrame(draw, fps: 20);
        };

        canvas.RequestAnimationFrame(draw, fps: 20);
        tree.UpdateDirty();
        tree.Render(context);

        Assert.Equal(0, calls);
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, context.GetBitmap().GetPixel(10, 10).ToArray());

        ((Square.Events.IFrameScheduledElement)canvas).OnFrameDue();
        tree.UpdateDirty();
        tree.Render(context);
        tree.CommitPresentedFrame();

        Assert.Equal(1, calls);
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, context.GetBitmap().GetPixel(10, 10).ToArray());

        tree.UpdateDirty();
        tree.Render(context);

        Assert.Equal(1, calls);
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, context.GetBitmap().GetPixel(10, 10).ToArray());
    }

    [Fact]
    public void ButtonHoverAndActiveStatesProvideDefaultVisualFeedback()
    {
        var button = new Button("Press") { Geometry = new Rect(2, 2, 100, 40) };
        var engine = new CssEngine();
        engine.ApplyStyles(button);

        var normalContext = CreateContext(110, 50);
        Render(button, normalContext);
        var normal = normalContext.GetBitmap().GetPixel(8, 8);

        button.SetState(ElementState.Hover, true);
        engine.ApplyStyles(button);
        var hoverContext = CreateContext(110, 50);
        Render(button, hoverContext);
        var hover = hoverContext.GetBitmap().GetPixel(8, 8);

        button.SetState(ElementState.Active, true);
        engine.ApplyStyles(button);
        var activeContext = CreateContext(110, 50);
        Render(button, activeContext);
        var active = activeContext.GetBitmap().GetPixel(8, 8);

        AssertPixel(normal, 239);
        AssertPixel(hover, 229);
        AssertPixel(active, 245);

        static void AssertPixel(ReadOnlySpan<byte> pixel, byte expected)
        {
            Assert.Equal(expected, pixel[0]);
            Assert.Equal(expected, pixel[1]);
            Assert.Equal(expected, pixel[2]);
            Assert.Equal(255, pixel[3]);
        }
    }

    [Fact]
    public void HtmlInputButtonSidecarPreservesHostBackgroundAndBorder()
    {
        var host = new Square.Html.HTMLInputElement { Type = "button", Value = "" };
        host.Style.Set("appearance", "auto");
        host.Style.Set("background-color", "#123456");
        host.Style.Set("border", "2px solid #654321");
        host.Style.Set("padding", "0");
        new CssEngine().ApplyStyles(host);
        host.Measure(new Size(100, 40));
        host.Arrange(new Rect(4, 4, 100, 40));
        var sidecar = Assert.IsType<Button>(Assert.Single(host.VisualSidecars));
        Assert.Same(host, sidecar.VisualParent);
        Assert.Equal("auto", sidecar.Style.Get("appearance"));

        using var context = CreateContext(112, 52);
        context.Clear(Color.White);
        Render(host, context);

        var bitmap = context.GetBitmap();
        var x = (int)sidecar.Geometry.X;
        var y = (int)sidecar.Geometry.Y;
        // Check the proxy's would-be native border and face as well as the host border.
        Assert.Equal(new byte[] { 0x56, 0x34, 0x12, 255 }, bitmap.GetPixel(x, y + 3).ToArray());
        Assert.Equal(new byte[] { 0x56, 0x34, 0x12, 255 }, bitmap.GetPixel(x + 3, y + 3).ToArray());
        Assert.Equal(new byte[] { 0x21, 0x43, 0x65, 255 }, bitmap.GetPixel(4, 20).ToArray());
    }

    [Fact]
    public void AppearanceNoneDisablesButtonNativeHoverChrome()
    {
        static int Brightness(ReadOnlySpan<byte> pixel) => pixel[0] + pixel[1] + pixel[2];

        var button = new Button("Press") { Geometry = new Rect(2, 2, 100, 40) };
        button.Style.Set("appearance", "none");
        button.Style.Set("background", "#0078d4");
        var engine = new CssEngine();
        engine.ApplyStyles(button);

        var normalContext = CreateContext(110, 50);
        Render(button, normalContext);
        var normal = normalContext.GetBitmap().GetPixel(8, 8);

        button.SetState(ElementState.Hover, true);
        engine.ApplyStyles(button);
        var hoverContext = CreateContext(110, 50);
        Render(button, hoverContext);
        var hover = hoverContext.GetBitmap().GetPixel(8, 8);

        Assert.Equal(normal[0], hover[0]);
        Assert.Equal(normal[1], hover[1]);
        Assert.Equal(normal[2], hover[2]);
        Assert.Equal(normal[3], hover[3]);
        Assert.Equal(Brightness(normal), Brightness(hover));
    }

    [Fact]
    public void AppearanceNoneDisablesInputNativeFrame()
    {
        static (byte B, byte G, byte R, byte A) Sample(Input input)
        {
            var context = CreateContext(90, 32);
            context.Clear(Color.FromRgb(255, 0, 0));
            Render(input, context);
            var pixel = context.GetBitmap().GetPixel(8, 8);
            return (pixel[0], pixel[1], pixel[2], pixel[3]);
        }

        var autoInput = new Input { Geometry = new Rect(4, 4, 80, 24) };
        new CssEngine().ApplyStyles(autoInput);
        var native = Sample(autoInput);
        Assert.True(native.R > 200 && native.G > 200 && native.B > 200, "appearance:auto should paint the native white input chrome");

        var noneInput = new Input { Geometry = new Rect(4, 4, 80, 24) };
        noneInput.Style.Set("appearance", "none");
        noneInput.Style.Set("background", "transparent");
        noneInput.Style.Set("border", "none");
        new CssEngine().ApplyStyles(noneInput);
        var unstyled = Sample(noneInput);
        Assert.Equal(255, unstyled.R);
        Assert.Equal(0, unstyled.G);
        Assert.Equal(0, unstyled.B);
    }

    [Fact]
    public void OverflowHiddenClipsRenderedChildrenToParentBounds()
    {
        var root = new View { Geometry = new Rect(0, 0, 40, 20) };
        root.Style.Set("overflow", "hidden");
        var child = new View { Geometry = new Rect(30, 0, 20, 20) };
        child.Style.Set("background", "#ff0000");
        root.Children.Add(child);
        var context = CreateContext(60, 30);
        context.Clear(Color.Transparent);
        var tree = new DisplayTree();
        tree.BuildFrom(root);

        tree.Render(context);

        var bitmap = context.GetBitmap();
        Assert.Equal(255, bitmap.Pixels[5 * bitmap.Stride + 35 * 4 + 2]);
        Assert.Equal(0, bitmap.Pixels[5 * bitmap.Stride + 45 * 4 + 3]);
    }

    [Fact]
    public void OverflowScrollTranslatesRenderedChildrenAndClipsToViewport()
    {
        var root = new View { Geometry = new Rect(0, 0, 20, 20) };
        root.Style.Set("overflow-y", "auto");
        root.SetScrollContentSize(new Size(20, 60));
        root.ScrollTop = 20;
        var child = new View { Geometry = new Rect(0, 20, 20, 20) };
        child.Style.Set("background", "#ff0000");
        root.Children.Add(child);
        var context = CreateContext(30, 30);
        context.Clear(Color.Transparent);
        var tree = new DisplayTree();
        tree.BuildFrom(root);

        tree.Render(context);

        var bitmap = context.GetBitmap();
        Assert.Equal(255, bitmap.Pixels[5 * bitmap.Stride + 5 * 4 + 2]);
        Assert.Equal(0, bitmap.Pixels[25 * bitmap.Stride + 5 * 4 + 3]);
    }

    [Fact]
    public void FixedElementRendersWithoutAncestorScrollTransformOrClip()
    {
        var root = new View();
        root.Style.Set("display", "block");
        root.Style.Set("overflow-y", "auto");
        var normal = new View();
        normal.Style.Set("display", "block");
        normal.Style.Set("height", "80px");
        var fixedElement = new View();
        fixedElement.Style.Set("display", "block");
        fixedElement.Style.Set("position", "fixed");
        fixedElement.Style.Set("top", "25px");
        fixedElement.Style.Set("width", "20px");
        fixedElement.Style.Set("height", "10px");
        fixedElement.Style.Set("background", "#ff0000");
        root.Children.Add(normal);
        root.Children.Add(fixedElement);
        var layout = new LayoutEngine();
        layout.Measure(root, new Size(40, 20));
        layout.Arrange(root, new Rect(0, 0, 40, 20));
        root.ScrollTop = 20;
        var context = CreateContext(40, 40);
        context.Clear(Color.Transparent);
        var tree = new DisplayTree();
        tree.BuildFrom(root);

        tree.Render(context);

        Assert.Equal(255, context.GetBitmap().GetPixel(5, 28)[2]);
        Assert.Equal(0, context.GetBitmap().GetPixel(5, 8)[3]);
    }

    [Fact]
    public void PopupRendersAboveFixedLayer()
    {
        var root = new View { Geometry = new Rect(0, 0, 40, 40) };
        var fixedElement = new View { Geometry = new Rect(5, 5, 20, 20) };
        fixedElement.Style.Set("position", "fixed");
        fixedElement.Style.Set("background", "#0000ff");
        var popup = new TestPopup(new Rect(5, 5, 20, 20));
        root.Children.Add(fixedElement);
        root.Children.Add(popup);
        var layout = new LayoutEngine();
        root.Style.Set("display", "block");
        fixedElement.Style.Set("display", "block");
        fixedElement.Style.Set("width", "20px");
        fixedElement.Style.Set("height", "20px");
        fixedElement.Style.Set("left", "5px");
        fixedElement.Style.Set("top", "5px");
        popup.Style.Set("display", "block");
        layout.Measure(root, new Size(40, 40));
        layout.Arrange(root, new Rect(0, 0, 40, 40));
        var context = CreateContext(40, 40);
        context.Clear(Color.Transparent);
        var tree = new DisplayTree();
        tree.BuildFrom(root);

        tree.Render(context);

        var pixel = context.GetBitmap().GetPixel(10, 10);
        Assert.Equal(255, pixel[2]);
        Assert.Equal(0, pixel[0]);
    }

    [Fact]
    public void PopupRendersChildrenOnlyInTopLevelAnchoredPosition()
    {
        var root = new View { Geometry = new Rect(0, 0, 120, 100) };
        var anchor = new Button { Geometry = new Rect(50, 10, 30, 20) };
        var popup = new Popup
        {
            Geometry = new Rect(0, 0, 40, 30),
            Anchor = anchor,
            VerticalOffset = 2
        };
        popup.Style.Set("background", "#ff0000");
        var child = new View { Geometry = new Rect(5, 5, 10, 10) };
        child.Style.Set("background", "#0000ff");
        popup.Children.Add(child);
        root.Children.Add(anchor);
        root.Children.Add(popup);
        popup.Open();
        var context = CreateContext(120, 100);
        context.Clear(Color.Transparent);
        var tree = new DisplayTree();
        tree.BuildFrom(root);

        tree.Render(context);

        var bitmap = context.GetBitmap();
        Assert.Equal(0, bitmap.GetPixel(2, 2)[3]);
        Assert.Equal(255, bitmap.GetPixel(52, 34)[2]);
        Assert.Equal(255, bitmap.GetPixel(56, 38)[0]);
    }

    [Fact]
    public void PopupPaintsAuthorBorderInTopLevelLayer()
    {
        var root = new View { Geometry = new Rect(0, 0, 120, 100) };
        var anchor = new Button { Geometry = new Rect(50, 10, 30, 20) };
        var popup = new Popup
        {
            Geometry = new Rect(0, 0, 40, 30),
            Anchor = anchor,
            VerticalOffset = 2
        };
        popup.Style.CssText = "background: #ffffff; border: 2px solid #123456; border-radius: 0;";
        root.Children.Add(anchor);
        root.Children.Add(popup);
        popup.Open();
        using var context = CreateContext(120, 100);
        context.Clear(Color.Transparent);
        var tree = new DisplayTree();
        tree.BuildFrom(root);

        tree.Render(context);

        var pixel = context.GetBitmap().GetPixel(50, 40);
        Assert.Equal(0x12, pixel[2]);
        Assert.Equal(0x34, pixel[1]);
        Assert.Equal(0x56, pixel[0]);
    }

    [Fact]
    public void ModalDialogRendersBackdropAndCenteredContent()
    {
        var document = new UIDocument();
        document.Body.Geometry = new Rect(0, 0, 120, 100);
        var dialog = new Dialog { Geometry = new Rect(0, 0, 40, 30) };
        dialog.Style.Set("background", "#ff0000");
        document.Body.Children.Add(dialog);
        dialog.Open();
        var context = CreateContext(120, 100);
        context.Clear(Color.White);
        var tree = new DisplayTree();
        tree.BuildFrom(document.Body);

        tree.Render(context);

        var bitmap = context.GetBitmap();
        var backdrop = bitmap.GetPixel(5, 5);
        Assert.True(backdrop[0] < 200 && backdrop[1] < 200 && backdrop[2] < 200);
        Assert.Equal(255, bitmap.GetPixel(60, 50)[2]);
    }

    [Fact]
    public void DialogDescendantsRenderComputedAutoAndAuthorNoneChrome()
    {
        var window = new AppWindow("Dialog chrome", 240, 160);
        var document = Assert.IsType<UIDocument>(window.Document);
        document.Ui.Geometry = new Rect(0, 0, 240, 160);
        document.Body.Geometry = document.Ui.Geometry;
        var dialog = new Dialog { Geometry = new Rect(0, 0, 180, 120) };
        dialog.Style.Set("background", "#010203");
        var autoInput = new Input { Geometry = new Rect(10, 12, 70, 24) };
        var autoButton = new Button("Auto") { Geometry = new Rect(90, 12, 70, 24) };
        var authorInput = new Input { Geometry = new Rect(10, 52, 70, 24) };
        var authorButton = new Button("None") { Geometry = new Rect(90, 52, 70, 24) };
        authorInput.SetProperty("class", "author-none");
        authorButton.SetProperty("class", "author-none");
        dialog.Children.Add(autoInput);
        dialog.Children.Add(autoButton);
        dialog.Children.Add(authorInput);
        dialog.Children.Add(authorButton);
        window.Load(dialog);
        window.LoadGlobalCssText("""
            .author-none {
                appearance: none;
                background: #123456;
                border: 2px solid #abcdef;
            }
            """);
        var registerScope = typeof(AppWindow).GetMethod(
            "RegisterGlobalCssScope",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(registerScope);
        registerScope!.Invoke(window, [document.Ui]);
        document.Build();
        CssStyleReconciler.ReapplyScopesToTree(document.Ui);

        Assert.Equal("auto", autoInput.Style.Get("appearance"));
        Assert.Equal("Field", autoInput.Style.Get("background-color"));
        Assert.Equal("inset", autoInput.Style.Get("border-top-style"));
        Assert.Equal("#767676", autoInput.Style.Get("border-top-color"));
        Assert.Equal("auto", autoButton.Style.Get("appearance"));
        Assert.Equal("ButtonFace", autoButton.Style.Get("background-color"));
        Assert.Equal("ButtonBorder", autoButton.Style.Get("border-top-color"));
        Assert.Equal("none", authorInput.Style.Get("appearance"));
        Assert.Equal("#123456", authorInput.Style.Get("background"));
        Assert.Equal("#abcdef", authorInput.Style.Get("border-top-color"));
        Assert.Equal("none", authorButton.Style.Get("appearance"));

        dialog.Open();
        using var context = CreateContext(240, 160);
        context.Clear(Color.White);
        var tree = new DisplayTree();
        tree.BuildFrom(document.Ui);
        tree.Render(context);
        context.Present();
        tree.CommitPresentedFrame();

        var popupOffset = new Point(
            (document.Ui.Geometry.Width - dialog.Geometry.Width) / 2f + dialog.HorizontalOffset,
            (document.Ui.Geometry.Height - dialog.Geometry.Height) / 2f + dialog.VerticalOffset);
        var bitmap = context.GetBitmap();
        AssertControlChrome(bitmap, autoInput.Geometry, popupOffset, Color.White, expectAuthorBorder: false);
        AssertControlEdges(bitmap, autoButton.Geometry, popupOffset, expectAuthorBorder: false);
        var face = bitmap.GetPixel(
            (int)(popupOffset.X + autoButton.Geometry.Right) - 9,
            (int)(popupOffset.Y + autoButton.Geometry.Y) + 8);
        Assert.True(face[0] > 200 && face[1] > 200 && face[2] > 200,
            "Default button must paint its light UA face above the dark dialog background.");
        AssertControlChrome(bitmap, authorInput.Geometry, popupOffset, Color.FromRgb(0x12, 0x34, 0x56), expectAuthorBorder: true);
        AssertControlChrome(bitmap, authorButton.Geometry, popupOffset, Color.FromRgb(0x12, 0x34, 0x56), expectAuthorBorder: true);
        CssStyleReconciler.UnregisterScopesForTree(document.Ui);
    }

    [Theory]
    [InlineData("button-hover")]
    [InlineData("button-active")]
    [InlineData("button-focus")]
    [InlineData("button-disabled")]
    [InlineData("input-focus")]
    [InlineData("input-disabled")]
    public void DialogControlStateDirtyRenderMatchesFullFrame(string state)
    {
        var document = new UIDocument();
        document.Ui.Geometry = new Rect(0, 0, 260, 170);
        document.Body.Geometry = document.Ui.Geometry;
        var dialog = new Dialog { Geometry = new Rect(0, 0, 190, 110) };
        dialog.Style.Set("background", "#010203");
        var button = new Button("State") { Geometry = new Rect(15, 15, 70, 28) };
        var input = new Input { Geometry = new Rect(100, 15, 70, 28), Value = "Input" };
        dialog.Children.Add(button);
        dialog.Children.Add(input);
        document.Body.Children.Add(dialog);
        var engine = new CssEngine();
        engine.ApplyStylesToTree(document.Ui);
        dialog.Open();
        button.Unfocus();
        input.Unfocus();

        using var context = CreateContext(260, 170);
        context.Clear(Color.White);
        var tree = new DisplayTree();
        tree.BuildFrom(document.Ui);
        tree.Render(context);
        context.Present();
        tree.CommitPresentedFrame();

        switch (state)
        {
            case "button-hover": button.SetState(ElementState.Hover, true); break;
            case "button-active": button.SetState(ElementState.Active, true); break;
            case "button-focus": button.Focus(); break;
            case "button-disabled": button.IsDisabled = true; break;
            case "input-focus": input.Focus(); break;
            case "input-disabled": input.IsDisabled = true; break;
        }
        engine.ApplyStylesToTree(document.Ui);
        tree.UpdateDirty();
        var dirty = tree.CollectDirtyRects();
        Assert.NotEmpty(dirty);
        var union = UnionAll(dirty);
        context.Clear(Color.White, union);
        tree.Render(context, union);
        context.Present([union]);
        tree.CommitPresentedFrame();

        using var expected = CreateContext(260, 170);
        expected.Clear(Color.White);
        tree.Render(expected);
        AssertBitmapEqual(expected.GetBitmap(), context.GetBitmap());

        var popupOffset = new Point(
            (document.Ui.Geometry.Width - dialog.Geometry.Width) / 2f + dialog.HorizontalOffset,
            (document.Ui.Geometry.Height - dialog.Geometry.Height) / 2f + dialog.VerticalOffset);
        AssertControlEdges(context.GetBitmap(), button.Geometry, popupOffset, expectAuthorBorder: false);
        AssertControlEdges(context.GetBitmap(), input.Geometry, popupOffset, expectAuthorBorder: false);
    }

    [Fact]
    public void MenuPopupRendersChecksSeparatorsAndSubmenuArrow()
    {
        var root = new View { Geometry = new Rect(0, 0, 320, 220) };
        var menu = new Menu { Geometry = new Rect(0, 0, 220, 110) };
        var checkedItem = new MenuItem
        {
            TextContent = "Grid",
            IsCheckable = true,
            IsChecked = true,
            Geometry = new Rect(0, 0, 220, 32)
        };
        var separator = new MenuSeparator { Geometry = new Rect(0, 32, 220, 9) };
        var submenuOwner = new MenuItem { TextContent = "Export", Geometry = new Rect(0, 41, 220, 32) };
        submenuOwner.Children.Add(new Menu { Geometry = new Rect(0, 0, 180, 60) });
        menu.Children.Add(checkedItem);
        menu.Children.Add(separator);
        menu.Children.Add(submenuOwner);
        root.Children.Add(menu);
        menu.OpenAt(new Point(20, 20));
        var context = CreateContext(320, 220);
        context.Clear(Color.White);
        var tree = new DisplayTree();
        tree.BuildFrom(root);

        tree.Render(context);

        var bitmap = context.GetBitmap();
        Assert.True(CountColorNear(bitmap, Color.FromRgb(32, 36, 40), 20) > 20);
        Assert.True(CountColorNear(bitmap, Color.FromRgb(218, 221, 225), 12) > 50);
        Assert.Equal(255, bitmap.GetPixel(30, 26)[3]);
    }

    [Fact]
    public void LaidOutMenuPopupRendersEveryRow()
    {
        var root = new View();
        root.Style.Set("display", "flex");
        root.Style.Set("flex-direction", "column");
        var bar = new MenuBar();
        var owner = new MenuItem { TextContent = "File" };
        var menu = new Menu();
        menu.Style.Set("background-color", "#123456");
        menu.Children.Add(new MenuItem { TextContent = "New" });
        menu.Children.Add(new MenuItem { TextContent = "Open" });
        menu.Children.Add(new MenuSeparator());
        menu.Children.Add(new MenuItem { TextContent = "Export" });
        owner.Children.Add(menu);
        bar.Children.Add(owner);
        root.Children.Add(bar);
        var layout = new LayoutEngine();
        layout.Measure(root, new Size(320, 220));
        layout.Arrange(root, new Rect(0, 0, 320, 220));
        menu.OpenFor(owner);
        var context = CreateContext(320, 220);
        context.Clear(Color.White);
        var tree = new DisplayTree();
        tree.BuildFrom(root);

        tree.Render(context);

        Assert.Equal(105, menu.PopupBounds.Height);
        var pixel = context.GetBitmap().GetPixel(230, 90);
        Assert.Equal(0x56, pixel[0]);
        Assert.Equal(0x34, pixel[1]);
        Assert.Equal(0x12, pixel[2]);
    }

    [Fact]
    public void MenuBarPaintUsesCustomBackgroundAcrossItsGeometry()
    {
        var bar = new MenuBar { Geometry = new Rect(0, 0, 200, 32) };
        bar.Style.Set("background-color", "#123456");
        var context = CreateContext(220, 50);
        context.Clear(Color.White);

        bar.Paint(context);

        var pixel = context.GetBitmap().GetPixel(190, 16);
        Assert.Equal(0x56, pixel[0]);
        Assert.Equal(0x34, pixel[1]);
        Assert.Equal(0x12, pixel[2]);
    }

    [Theory]
    [InlineData("Input")]
    [InlineData("TextArea")]
    [InlineData("Select")]
    public void FocusedAppearanceNoneControlHonorsAuthorRoundedOutline(string kind)
    {
        UIElement control = kind switch
        {
            "Input" => new Input(),
            "TextArea" => new TextArea(),
            "Select" => new Select(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        control.Geometry = new Rect(12, 12, 80, 32);
        control.Style.CssText =
            "appearance: none; background-color: #ffffff; border: 1px solid #345678; " +
            "border-radius: 8px; outline: 2px solid #ff0000; outline-offset: 2px;";
        control.Focus();
        var context = CreateContext(110, 60);
        context.Clear(Color.White);
        var tree = new DisplayTree();
        tree.BuildFrom(control);

        tree.Render(context);

        var side = context.GetBitmap().GetPixel(8, 28);
        Assert.Equal(0, side[0]);
        Assert.Equal(0, side[1]);
        Assert.Equal(255, side[2]);
        var corner = context.GetBitmap().GetPixel(8, 8);
        Assert.Equal(255, corner[0]);
        Assert.Equal(255, corner[1]);
        Assert.Equal(255, corner[2]);
    }

    [Fact]
    public void FocusedInputWithAuthorRadiusUsesRoundedUaOutline()
    {
        var input = new Input { Geometry = new Rect(12, 12, 80, 32) };
        input.Style.Set("border-radius", "8px");
        input.Focus();
        new CssEngine().ApplyStyles(input);
        Assert.True(Color.TryParse("Highlight", out var highlight));
        var context = CreateContext(110, 60);
        context.Clear(Color.White);
        var tree = new DisplayTree();
        tree.BuildFrom(input);

        tree.Render(context);

        var highlightPixels = new List<Point>();
        for (var y = 8; y < 48; y++)
        for (var x = 8; x < 100; x++)
        {
            var pixel = context.GetBitmap().GetPixel(x, y);
            if (pixel[2] == highlight.R && pixel[1] == highlight.G && pixel[0] == highlight.B)
                highlightPixels.Add(new Point(x, y));
        }
        Assert.NotEmpty(highlightPixels);
        Assert.Contains(highlightPixels, point => point.X <= 12 && point.Y is > 18 and < 38);
        Assert.DoesNotContain(highlightPixels, point => point.X <= 12 && point.Y <= 12);
    }

    [Fact]
    public void RetainedRendererDrawsFocusedTextCarets()
    {
        var controls = new UIElement[] { new Input(), new TextArea() };

        foreach (var control in controls)
        {
            control.Geometry = new Rect(4, 4, 220, 80);
            control.Focus();
            var context = CreateContext(240, 100);
            context.Clear(Color.White);
            var tree = new DisplayTree();
            tree.BuildFrom(control);

            tree.Render(context);

            Assert.True(ContainsBgra(context.GetBitmap(), 0, 0, 0, 255));
        }
    }

    [Fact]
    public void DirtyRenderRepaintsFocusedInputOutsideParentBounds()
    {
        var root = new View { Geometry = new Rect(0, 0, 280, 100) };
        var wrapper = new View { Geometry = new Rect(0, 0, 20, 20) };
        var input = new Input
        {
            Geometry = new Rect(40, 30, 200, 36),
            Value = "Still visible"
        };
        wrapper.Children.Add(input);
        root.Children.Add(wrapper);

        var context = CreateContext(280, 100);
        context.Clear(Color.White);
        var tree = new DisplayTree();
        tree.BuildFrom(root);
        tree.Render(context);
        context.Present();
        tree.CommitPresentedFrame();

        input.Focus();
        tree.UpdateDirty();
        var dirty = tree.CollectDirtyRects();
        var union = dirty[0];
        for (var i = 1; i < dirty.Count; i++)
            union = DisplayTree.Union(union, dirty[i]);
        context.Clear(Color.White, union);
        context.PushClip(union);
        tree.Render(context, union);
        context.PopClip();
        context.Present([union]);
        tree.CommitPresentedFrame();

        var expectedRoot = new View { Geometry = root.Geometry };
        var expectedWrapper = new View { Geometry = wrapper.Geometry };
        var expectedInput = new Input { Geometry = input.Geometry, Value = input.Value };
        expectedInput.Focus();
        expectedWrapper.Children.Add(expectedInput);
        expectedRoot.Children.Add(expectedWrapper);
        var expectedContext = CreateContext(280, 100);
        expectedContext.Clear(Color.White);
        var expectedTree = new DisplayTree();
        expectedTree.BuildFrom(expectedRoot);
        expectedTree.Render(expectedContext);

        AssertRegionEqual(expectedContext.GetBitmap(), context.GetBitmap(), union);
    }

    [Fact]
    public void DirtyRenderRepaintsAllInputBordersAfterDialogInputLosesFocus()
    {
        var document = new UIDocument();
        document.Ui.Geometry = new Rect(0, 0, 500, 300);
        document.Body.Geometry = document.Ui.Geometry;
        var dialog = new Dialog { Geometry = new Rect(0, 0, 300, 160) };
        var input = new Input { Geometry = new Rect(20, 50, 220, 36), Value = "Dialog input" };
        dialog.Children.Add(input);
        document.Body.Children.Add(dialog);
        dialog.Open();
        input.Focus();
        var context = CreateContext(500, 300);
        context.Clear(Color.White);
        var tree = new DisplayTree();
        tree.BuildFrom(document.Ui);
        tree.Render(context);
        context.Present();
        tree.CommitPresentedFrame();

        input.Unfocus();
        tree.UpdateDirty();
        var dirty = tree.CollectDirtyRects();
        var union = dirty.Aggregate(DisplayTree.Union);
        context.Clear(Color.White, union);
        context.PushClip(union);
        tree.Render(context, union);
        context.PopClip();
        context.Present([union]);
        tree.CommitPresentedFrame();

        var popupX = (document.Ui.Geometry.Width - dialog.Geometry.Width) / 2f;
        var popupY = (document.Ui.Geometry.Height - dialog.Geometry.Height) / 2f + dialog.VerticalOffset;
        var left = (int)(popupX + input.Geometry.X);
        var top = (int)(popupY + input.Geometry.Y);
        var right = (int)(popupX + input.Geometry.Right) - 1;
        var bottom = (int)(popupY + input.Geometry.Bottom) - 1;
        var bitmap = context.GetBitmap();
        AssertBorderPixel(bitmap, left + 20, top);
        AssertBorderPixel(bitmap, left + 20, bottom);
        AssertBorderPixel(bitmap, left, top + 10);
        AssertBorderPixel(bitmap, right, top + 10);
    }

    [Fact]
    public void DirtyRenderReplaysCommandsThatExtendOutsideElementBounds()
    {
        var element = new OverflowPaintElement
        {
            Geometry = new Rect(0, 0, 10, 10),
            PaintRect = new Rect(40, 4, 30, 12)
        };
        var context = CreateContext(90, 30);
        context.Clear(Color.White);
        var tree = new DisplayTree();
        tree.BuildFrom(element);
        tree.Render(context);
        context.Present();
        tree.CommitPresentedFrame();

        context.Clear(Color.White, new Rect(45, 6, 10, 8));
        tree.Render(context, new Rect(45, 6, 10, 8));
        context.Present(new[] { new Rect(45, 6, 10, 8) });
        tree.CommitPresentedFrame();

        var bitmap = context.GetBitmap();
        var insideDirtyIndex = 8 * bitmap.Stride + 50 * 4;
        var outsideDirtyIndex = 8 * bitmap.Stride + 42 * 4;
        Assert.Equal(255, bitmap.Pixels[insideDirtyIndex + 2]);
        Assert.Equal(255, bitmap.Pixels[outsideDirtyIndex + 2]);
    }

    [Fact]
    public void NestedClipIntersectsDirtyClip()
    {
        var context = CreateContext(30, 20);
        context.Clear(Color.White);
        context.PushClip(new Rect(0, 0, 10, 20));
        context.PushClip(new Rect(5, 0, 20, 20));
        context.FillRect(new Rect(0, 0, 30, 20), new SolidColorBrush(Color.Red));
        context.PopClip();
        context.PopClip();

        var bitmap = context.GetBitmap();
        Assert.Equal(255, bitmap.Pixels[5 * bitmap.Stride + 7 * 4 + 2]);
        Assert.Equal(255, bitmap.Pixels[5 * bitmap.Stride + 15 * 4]);
        Assert.Equal(255, bitmap.Pixels[5 * bitmap.Stride + 15 * 4 + 1]);
        Assert.Equal(255, bitmap.Pixels[5 * bitmap.Stride + 15 * 4 + 2]);
    }

    [Fact]
    public void LinearAndRadialGradientsVaryAcrossTheirGeometry()
    {
        var context = CreateContext(40, 20);
        context.FillRect(
            new Rect(0, 0, 20, 20),
            new LinearGradientBrush(
                Point.Zero, new Point(20, 0),
                new GradientStop(0, Color.Red),
                new GradientStop(1, Color.Blue)));
        context.FillGeometry(
            new EllipseGeometry(new Point(30, 10), 10, 10),
            new RadialGradientBrush(
                new Point(30, 10), 10,
                new GradientStop(0, Color.White),
                new GradientStop(1, Color.Black)));

        var bitmap = context.GetBitmap();
        Assert.True(bitmap.GetPixel(2, 10)[2] > bitmap.GetPixel(17, 10)[2]);
        Assert.True(bitmap.GetPixel(17, 10)[0] > bitmap.GetPixel(2, 10)[0]);
        Assert.True(bitmap.GetPixel(30, 10)[2] > bitmap.GetPixel(38, 10)[2]);
    }

    [Fact]
    public void GeometryClipsRejectPixelsInsideOnlyTheirBounds()
    {
        var context = CreateContext(60, 20);
        context.Clear(Color.Black);
        context.PushClip(new RoundedRectGeometry(new Rect(0, 0, 20, 20), 8, 8));
        context.FillRect(new Rect(0, 0, 20, 20), new SolidColorBrush(Color.Red));
        context.PopClip();
        context.PushClip(new EllipseGeometry(new Point(30, 10), 10, 10));
        context.FillRect(new Rect(20, 0, 20, 20), new SolidColorBrush(Color.Green));
        context.PopClip();
        context.PushClip(PathGeometry.Create()
            .MoveTo(new Point(40, 20))
            .LineTo(new Point(50, 0))
            .LineTo(new Point(60, 20))
            .Close());
        context.FillRect(new Rect(40, 0, 20, 20), new SolidColorBrush(Color.Blue));
        context.PopClip();

        var bitmap = context.GetBitmap();
        Assert.Equal(0, bitmap.GetPixel(0, 0)[2]);
        Assert.Equal(255, bitmap.GetPixel(10, 10)[2]);
        Assert.Equal(0, bitmap.GetPixel(20, 0)[1]);
        Assert.Equal(255, bitmap.GetPixel(30, 10)[1]);
        Assert.Equal(0, bitmap.GetPixel(40, 0)[0]);
        Assert.Equal(255, bitmap.GetPixel(50, 10)[0]);
    }

    [Fact]
    public void InputCaretAccountsForMixedHalfWidthAndFullWidthText()
    {
        var input = new Input { Value = "A中Ｂ", Geometry = new Rect(4, 4, 220, 36) };
        var asciiInput = new Input { Value = "ABC", Geometry = new Rect(4, 4, 220, 36) };
        input.Focus();
        asciiInput.Focus();
        var context = CreateContext(240, 50);
        context.Clear(Color.White);
        var tree = new DisplayTree();
        tree.BuildFrom(input);

        tree.Render(context);

        Assert.True(input.CaretRect.X > asciiInput.CaretRect.X);
        var expectedCaretX = (int)input.CaretRect.X;
        var pixel = expectedCaretX * 4 + ((int)input.CaretRect.Y + 2) * context.GetBitmap().Stride;
        Assert.Equal(0, context.GetBitmap().Pixels[pixel]);
        Assert.Equal(0, context.GetBitmap().Pixels[pixel + 1]);
        Assert.Equal(0, context.GetBitmap().Pixels[pixel + 2]);
    }

    [Fact]
    public void FocusedTextSelectionIsRendered()
    {
        var input = new Input { Value = "Select", Geometry = new Rect(4, 4, 220, 36) };
        input.Focus();
        input.SelectAll();
        var context = CreateContext(240, 50);
        context.Clear(Color.White);
        var tree = new DisplayTree();
        tree.BuildFrom(input);

        tree.Render(context);

        var bitmap = context.GetBitmap();
        var hasChromeBlueBackground = false;
        var hasWhiteForeground = false;
        var selectionTop = (int)input.Geometry.Y;
        var selectionBottom = (int)input.Geometry.Bottom;
        for (var y = selectionTop; y < selectionBottom; y++)
        {
            for (var x = 12; x < (int)input.CaretRect.X; x++)
            {
                var index = y * bitmap.Stride + x * 4;
                hasChromeBlueBackground |= bitmap.Pixels[index] == 255 && bitmap.Pixels[index + 1] == 144 && bitmap.Pixels[index + 2] == 51;
                hasWhiteForeground |= bitmap.Pixels[index] > 220 && bitmap.Pixels[index + 1] > 220 && bitmap.Pixels[index + 2] > 220;
            }
        }

        Assert.True(hasChromeBlueBackground);
        Assert.True(hasWhiteForeground);
    }

    [Fact]
    public void InputSelectionForegroundDoesNotBlendWithTextColor()
    {
        var colored = new Input { Value = "Select", Geometry = new Rect(4, 4, 220, 36) };
        colored.Style.Set("color", "#b42318");
        colored.Focus();
        colored.SelectAll();
        var plain = new Input { Value = "Select", Geometry = new Rect(4, 4, 220, 36) };
        plain.Focus();
        plain.SelectAll();

        var coloredContext = CreateContext(240, 50);
        coloredContext.Clear(Color.White);
        var coloredTree = new DisplayTree();
        coloredTree.BuildFrom(colored);
        coloredTree.Render(coloredContext);

        var plainContext = CreateContext(240, 50);
        plainContext.Clear(Color.White);
        var plainTree = new DisplayTree();
        plainTree.BuildFrom(plain);
        plainTree.Render(plainContext);

        AssertBitmapEqual(plainContext.GetBitmap(), coloredContext.GetBitmap());
    }

    [Fact]
    public void TextSelectionBoundsCoverGlyphDescenders()
    {
        var root = new View { Geometry = new Rect(0, 0, 100, 50) };
        var text = new Square.Controls.Text("pg")
        {
            FontSize = 20,
            Geometry = new Rect(4, 4, 80, 30)
        };
        root.Children.Add(text);
        var tree = new DisplayTree();
        tree.BuildFrom(root);

        var fragment = Assert.Single(tree.CollectTextFragments(root));
        var rasterizer = new SystemGlyphRasterizer();
        var font = new Font("Segoe UI", 20);
        var p = rasterizer.Rasterize(font, 'p');
        var g = rasterizer.Rasterize(font, 'g');
        var lineHeight = TextMetrics.GetLineHeight(font, TextLayout.DefaultLineHeight);
        var baseline = TextMetrics.GetBaselineOffset(font, lineHeight);
        var expectedBottom = baseline + Math.Max(p?.OffsetY + p?.Height ?? 0, g?.OffsetY + g?.Height ?? 0);

        Assert.All(fragment.Characters, character =>
            Assert.True(character.Bounds.Height >= expectedBottom));
    }

    [Fact]
    public void RichTextSelectionUsesCssBackgroundAndForeground()
    {
        var editor = new RichTextEditor(RichTextDocument.FromPlainText("Select"))
        {
            Geometry = new Rect(4, 4, 220, 50)
        };
        editor.Style.Set("selection-background-color", "#123456");
        editor.Style.Set("selection-color", "#fedcba");
        editor.SelectAll();
        var context = CreateContext(240, 60);
        context.Clear(Color.White);
        var tree = new DisplayTree();
        tree.BuildFrom(editor);

        tree.Render(context);

        Assert.True(ContainsBgra(context.GetBitmap(), 0x56, 0x34, 0x12, 0xff));
        Assert.True(ContainsNearBgr(context.GetBitmap(), 0xba, 0xdc, 0xfe));
    }

    [Fact]
    public void RichTextSelectionForegroundDoesNotBlendWithRunColor()
    {
        var colored = new RichTextEditor(new RichTextDocument([
            RichTextBlock.Paragraph(new RichTextRun("Select", new RichTextMarks(Foreground: "#b42318")))
        ]))
        {
            Geometry = new Rect(4, 4, 220, 50)
        };
        colored.SelectAll();

        var plain = new RichTextEditor(RichTextDocument.FromPlainText("Select"))
        {
            Geometry = new Rect(4, 4, 220, 50)
        };
        plain.SelectAll();

        var coloredContext = CreateContext(240, 60);
        coloredContext.Clear(Color.White);
        var coloredTree = new DisplayTree();
        coloredTree.BuildFrom(colored);
        coloredTree.Render(coloredContext);

        var plainContext = CreateContext(240, 60);
        plainContext.Clear(Color.White);
        var plainTree = new DisplayTree();
        plainTree.BuildFrom(plain);
        plainTree.Render(plainContext);

        AssertBitmapEqual(plainContext.GetBitmap(), coloredContext.GetBitmap());
    }

    [Fact]
    public void CompactLineHeightSelectionCoversNaturalFontHeight()
    {
        var input = new Input { Value = "Compact", Geometry = new Rect(4, 4, 220, 30) };
        input.Style.Set("font-size", "14px");
        input.Style.Set("line-height", "14px");
        input.Focus();
        input.SelectAll();
        var context = CreateContext(240, 40);
        context.Clear(Color.White);
        var tree = new DisplayTree();
        tree.BuildFrom(input);

        tree.Render(context);

        var bitmap = context.GetBitmap();
        var highlightedRows = 0;
        for (var y = (int)input.Geometry.Y; y < (int)input.Geometry.Bottom; y++)
        {
            var hasSelectionPixel = false;
            for (var x = 12; x < (int)input.CaretRect.X; x++)
            {
                var index = y * bitmap.Stride + x * 4;
                hasSelectionPixel |= bitmap.Pixels[index] == 255 &&
                    bitmap.Pixels[index + 1] == 144 && bitmap.Pixels[index + 2] == 51;
            }
            if (hasSelectionPixel) highlightedRows++;
        }

        // 紧凑行高（14px）时选区仍须覆盖字体的自然墨迹高度（ascent+descent）。
        // 允许 1 行容差：选区矩形为浮点边界，整数像素行计数可能比高度少 1。
        var font = global::Square.Text.FontManager.Instance.FromCss("sans-serif", null, null, null, 14f);
        var metrics = TextMetrics.GetFontMetrics(font);
        // 选区按行盒（ascent+descent）覆盖；FontMetrics.Height 现在是字体表墨迹包围盒，含离群字形。
        var naturalHeight = Math.Max(0, -metrics.Ascent) + Math.Max(0, metrics.Descent);
        Assert.True(highlightedRows >= Math.Ceiling(naturalHeight) - 1,
            $"selection covered {highlightedRows} rows, natural font height {naturalHeight:F1}");
    }


    [Fact]
    public void FocusedCaretBlinkOnlyRepaintsAtVisibilityEdges()
    {
        var input = new Input { Value = "Blink", Geometry = new Rect(4, 4, 220, 36) };
        input.Focus();
        var context = CreateContext(240, 50);
        var tree = new DisplayTree();

        context.Clear(Color.White);
        tree.BuildFrom(input);
        tree.Render(context);
        var caretPixel = ((int)input.CaretRect.Y + 2) * context.GetBitmap().Stride + (int)input.CaretRect.X * 4;
        Assert.Equal(0, context.GetBitmap().Pixels[caretPixel]);
        input.ClearPaintDirty();

        Assert.False(input.ToggleCaretBlink());
        Thread.Sleep(720);
        Assert.True(input.ToggleCaretBlink());
        Assert.False(input.IsPaintFullDirty);
        Assert.Single(input.PaintDirtyRects);
        for (var i = 0; i < 20; i++) Assert.False(input.ToggleCaretBlink());
        context.Clear(Color.White);
        tree.BuildFrom(input);
        tree.Render(context);
        Assert.Equal(255, context.GetBitmap().Pixels[caretPixel]);

        input.ClearPaintDirty();
        Thread.Sleep(470);
        Assert.True(input.ToggleCaretBlink());
        Assert.Single(input.PaintDirtyRects);
        context.Clear(Color.White);
        tree.BuildFrom(input);
        tree.Render(context);
        Assert.Equal(0, context.GetBitmap().Pixels[caretPixel]);

        input.ResetCaretBlink();
        Assert.False(input.ToggleCaretBlink());
    }

    [Fact]
    public void RetainedRendererReplaysGeometryCommands()
    {
        var radio = new Radio { IsChecked = true, Geometry = new Rect(4, 4, 100, 24) };
        new CssEngine().ApplyStyles(radio);
        var context = CreateContext(120, 40);
        context.Clear(Color.White);
        var tree = new DisplayTree();
        tree.BuildFrom(radio);

        tree.Render(context);

        Assert.True(ContainsBgra(context.GetBitmap(), 255, 117, 0, 255));
    }

    [Fact]
    public void OpenSelectRendersAboveLaterSiblings()
    {
        var root = new View { Geometry = new Rect(0, 0, 240, 170) };
        var select = new Select
        {
            Geometry = new Rect(10, 10, 220, 36),
            Options = ["Blue", "Green", "Orange"],
            Value = "Blue"
        };
        var laterText = new Square.Controls.Text("For: ready")
        {
            Geometry = new Rect(10, 52, 220, 24)
        };
        root.Children.Add(select);
        root.Children.Add(laterText);
        var context = CreateContext(240, 170);
        context.Clear(Color.White);
        var tree = new DisplayTree();
        tree.BuildFrom(root);
        select.HandlePointerDown(new Point(20, 20));
        tree.UpdateDirty();

        tree.Render(context);

        var expectedRoot = new View { Geometry = root.Geometry };
        var expectedSelect = new Select
        {
            Geometry = select.Geometry,
            Options = select.Options,
            Value = select.Value
        };
        expectedRoot.Children.Add(expectedSelect);
        expectedSelect.HandlePointerDown(new Point(20, 20));
        var expectedContext = CreateContext(240, 170);
        expectedContext.Clear(Color.White);
        var expectedTree = new DisplayTree();
        expectedTree.BuildFrom(expectedRoot);
        expectedTree.Render(expectedContext);

        AssertRegionEqual(
            expectedContext.GetBitmap(),
            context.GetBitmap(),
            new Rect(10, 48, 220, 98));
    }

    [Fact]
    public void DirtyRenderOpensSelectPopupToMatchFullFrame()
    {
        var root = new View { Geometry = new Rect(0, 0, 240, 170) };
        var select = new Select
        {
            Geometry = new Rect(10, 10, 220, 36),
            Options = ["Blue", "Green", "Orange"],
            Value = "Blue"
        };
        root.Children.Add(select);
        var context = CreateContext(240, 170);
        context.Clear(Color.White);
        var tree = new DisplayTree();
        tree.BuildFrom(root);
        tree.Render(context);
        context.Present();
        tree.CommitPresentedFrame();

        select.HandlePointerDown(new Point(20, 20));
        tree.UpdateDirty();
        var dirty = tree.CollectDirtyRects();
        var union = dirty.Aggregate(DisplayTree.Union);
        context.Clear(Color.White, union);
        tree.Render(context, union);
        context.Present([union]);
        tree.CommitPresentedFrame();

        var expectedRoot = new View { Geometry = root.Geometry };
        var expectedSelect = new Select
        {
            Geometry = select.Geometry,
            Options = select.Options,
            Value = select.Value
        };
        expectedRoot.Children.Add(expectedSelect);
        expectedSelect.HandlePointerDown(new Point(20, 20));
        var expectedContext = CreateContext(240, 170);
        expectedContext.Clear(Color.White);
        var expectedTree = new DisplayTree();
        expectedTree.BuildFrom(expectedRoot);
        expectedTree.Render(expectedContext);

        AssertRegionEqual(expectedContext.GetBitmap(), context.GetBitmap(), union);
    }

    [Fact]
    public void DirtyRenderClearsClosedSelectPopupToMatchFullFrame()
    {
        var root = new View { Geometry = new Rect(0, 0, 240, 170) };
        var select = new Select
        {
            Geometry = new Rect(10, 10, 220, 36),
            Options = ["Blue", "Green", "Orange"],
            Value = "Blue"
        };
        var laterText = new Square.Controls.Text("For: ready")
        {
            Geometry = new Rect(10, 52, 220, 24)
        };
        root.Children.Add(select);
        root.Children.Add(laterText);
        select.HandlePointerDown(new Point(20, 20));

        var context = CreateContext(240, 170);
        context.Clear(Color.White);
        var tree = new DisplayTree();
        tree.BuildFrom(root);
        tree.Render(context);
        context.Present();
        tree.CommitPresentedFrame();

        select.CloseDropDown();
        tree.UpdateDirty();
        var dirty = tree.CollectDirtyRects();
        var union = dirty[0];
        for (var i = 1; i < dirty.Count; i++)
            union = DisplayTree.Union(union, dirty[i]);
        context.Clear(Color.White, union);
        tree.Render(context, union);
        context.Present([union]);
        tree.CommitPresentedFrame();

        var expectedRoot = new View { Geometry = root.Geometry };
        var expectedSelect = new Select
        {
            Geometry = select.Geometry,
            Options = select.Options,
            Value = select.Value
        };
        var expectedText = new Square.Controls.Text("For: ready") { Geometry = laterText.Geometry };
        expectedRoot.Children.Add(expectedSelect);
        expectedRoot.Children.Add(expectedText);
        var expectedContext = CreateContext(240, 170);
        expectedContext.Clear(Color.White);
        var expectedTree = new DisplayTree();
        expectedTree.BuildFrom(expectedRoot);
        expectedTree.Render(expectedContext);

        AssertRegionEqual(expectedContext.GetBitmap(), context.GetBitmap(), union);
    }

    [Fact]
    public void DirtyRenderWithTransformedVisualBoundsMatchesFullFrame()
    {
        var element = new TransformedColorElement
        {
            Geometry = new Rect(0, 0, 10, 10),
            FillColor = Color.Red
        };
        var context = CreateContext(140, 80);
        context.Clear(Color.White);
        var tree = new DisplayTree();
        tree.BuildFrom(element);
        tree.Render(context);
        context.Present();
        tree.CommitPresentedFrame();

        element.FillColor = Color.Green;
        element.InvalidatePaint();
        tree.UpdateDirty();
        var dirty = tree.CollectDirtyRects();
        var union = UnionAll(dirty);
        context.Clear(Color.White, union);
        tree.Render(context, union);
        context.Present([union]);
        tree.CommitPresentedFrame();

        var expected = new TransformedColorElement
        {
            Geometry = element.Geometry,
            FillColor = Color.Green
        };
        var expectedContext = CreateContext(140, 80);
        expectedContext.Clear(Color.White);
        var expectedTree = new DisplayTree();
        expectedTree.BuildFrom(expected);
        expectedTree.Render(expectedContext);

        AssertBitmapEqual(expectedContext.GetBitmap(), context.GetBitmap());
    }

    [Fact]
    public void HighDpiPartialFrameWithAnimatedTransformMatchesFullFrame()
    {
        var root = new View { Geometry = new Rect(0, 0, 120, 80) };
        var box = new PaintFillElement(Color.Red) { Geometry = new Rect(10, 10, 40, 30) };
        root.Children.Add(box);
        var tree = new DisplayTree();
        tree.BuildFrom(root);
        using var bitmap = new Bitmap(240, 160);
        using var context = new RenderContext(bitmap, new Size(120, 80), 2f);
        context.Clear(Color.White);
        tree.Render(context);
        context.Present();
        tree.CommitPresentedFrame();

        box.Style.SetAnimated("transform", "translate(30px, 20px)");
        tree.UpdateDirty();
        Assert.False(tree.RequiresFullFrame);
        var dirty = tree.CollectDirtyRects(context.CanvasSize);
        Assert.NotEmpty(dirty);
        foreach (var rect in dirty) context.Clear(Color.White, rect);
        tree.Render(context, dirty);
        context.Present(dirty);
        tree.CommitPresentedFrame();

        using var expectedBitmap = new Bitmap(240, 160);
        using var expectedContext = new RenderContext(expectedBitmap, new Size(120, 80), 2f);
        expectedContext.Clear(Color.White);
        tree.Render(expectedContext);
        AssertBitmapEqual(expectedContext.GetBitmap(), context.GetBitmap());
        AssertPixel(bitmap, 24, 24, Color.White);   // old physical location erased
        AssertPixel(bitmap, 90, 70, Color.Red);     // new location painted at 2x scale
    }

    private static void AssertRegionEqual(Bitmap expected, Bitmap actual, Rect region)
    {
        for (var y = Math.Max(0, (int)region.Top); y < Math.Min(expected.Height, (int)region.Bottom); y++)
            for (var x = Math.Max(0, (int)region.Left); x < Math.Min(expected.Width, (int)region.Right); x++)
            {
                var i = y * expected.Stride + x * 4;
                Assert.Equal(expected.Pixels.AsSpan(i, 4).ToArray(), actual.Pixels.AsSpan(i, 4).ToArray());
            }
    }

    private static void AssertBitmapEqual(Bitmap expected, Bitmap actual, string? diagnostics = null)
    {
        Assert.Equal(expected.Width, actual.Width);
        Assert.Equal(expected.Height, actual.Height);
        for (var i = 0; i < expected.Pixels.Length; i++)
        {
            if (expected.Pixels[i] == actual.Pixels[i]) continue;
            var pixel = i / 4;
            var x = pixel % expected.Width;
            var y = pixel / expected.Width;
            var exp = expected.Pixels.AsSpan(i - i % 4, 4).ToArray();
            var act = actual.Pixels.AsSpan(i - i % 4, 4).ToArray();
            throw new Xunit.Sdk.XunitException(
                $"Bitmap mismatch at byte {i} (pixel ({x},{y})): expected BGRA [{string.Join(",", exp)}] actual BGRA [{string.Join(",", act)}]" +
                (string.IsNullOrEmpty(diagnostics) ? "" : $" | {diagnostics}"));
        }
    }

    private static void AssertBorderPixel(Bitmap bitmap, int x, int y)
    {
        var pixel = bitmap.GetPixel(x, y);
        Assert.True(pixel[0] < 220 && pixel[1] < 220 && pixel[2] < 220,
            $"Expected border at ({x},{y}), got BGR=({pixel[0]},{pixel[1]},{pixel[2]})");
    }

    private static void AssertControlChrome(
        Bitmap bitmap,
        Rect geometry,
        Point popupOffset,
        Color expectedBackground,
        bool expectAuthorBorder)
    {
        AssertControlEdges(bitmap, geometry, popupOffset, expectAuthorBorder);
        var right = (int)(popupOffset.X + geometry.Right) - 1;
        var top = (int)(popupOffset.Y + geometry.Y);
        AssertPixel(bitmap, right - 8, top + 8, expectedBackground);
    }

    private static void AssertControlEdges(Bitmap bitmap, Rect geometry, Point popupOffset, bool expectAuthorBorder)
    {
        var left = (int)(popupOffset.X + geometry.X);
        var top = (int)(popupOffset.Y + geometry.Y);
        var right = (int)(popupOffset.X + geometry.Right) - 1;
        var bottom = (int)(popupOffset.Y + geometry.Bottom) - 1;
        var middleX = (left + right) / 2;
        var middleY = (top + bottom) / 2;
        var edges = new[]
        {
            Enumerable.Range(top, 4).Select(y => (middleX, y)),
            Enumerable.Range(right - 3, 4).Select(x => (x, middleY)),
            Enumerable.Range(bottom - 3, 4).Select(y => (middleX, y)),
            Enumerable.Range(left, 4).Select(x => (x, middleY))
        };
        foreach (var edge in edges)
            AssertBorderEdge(bitmap, edge, expectAuthorBorder);
    }

    private static void AssertBorderEdge(Bitmap bitmap, IEnumerable<(int X, int Y)> edge, bool expectAuthorBorder)
    {
        var samples = edge.Select(point => (point, Pixel: bitmap.GetPixel(point.X, point.Y).ToArray())).ToArray();
        var found = expectAuthorBorder
            ? samples.Any(sample => sample.Pixel[0] == 0xef && sample.Pixel[1] == 0xcd && sample.Pixel[2] == 0xab)
            : samples.Any(sample => sample.Pixel[0] < 220 && sample.Pixel[1] < 220 && sample.Pixel[2] < 220);
        Assert.True(found,
            $"Expected border in [{string.Join(", ", samples.Select(sample => $"({sample.point.X},{sample.point.Y})=" +
                $"{sample.Pixel[0]}/{sample.Pixel[1]}/{sample.Pixel[2]}"))}].");
    }

    private static void AssertPixel(Bitmap bitmap, int x, int y, Color expected)
    {
        var pixel = bitmap.GetPixel(x, y);
        Assert.True(
            pixel[0] == expected.B && pixel[1] == expected.G && pixel[2] == expected.R && pixel[3] == expected.A,
            $"Expected BGRA=({expected.B},{expected.G},{expected.R},{expected.A}) at ({x},{y}), " +
            $"got ({pixel[0]},{pixel[1]},{pixel[2]},{pixel[3]}).");
    }

    private static Rect UnionAll(IReadOnlyList<Rect> rects)
    {
        Assert.NotEmpty(rects);
        var union = rects[0];
        for (var i = 1; i < rects.Count; i++)
            union = DisplayTree.Union(union, rects[i]);
        return union;
    }

    private static bool ContainsBgra(Bitmap bitmap, byte blue, byte green, byte red, byte alpha)
    {
        for (var i = 0; i < bitmap.Pixels.Length; i += 4)
        {
            if (bitmap.Pixels[i] == blue && bitmap.Pixels[i + 1] == green &&
                bitmap.Pixels[i + 2] == red && bitmap.Pixels[i + 3] == alpha)
                return true;
        }

        return false;
    }

    private static bool ContainsNearBgr(Bitmap bitmap, byte blue, byte green, byte red, int tolerance = 24)
    {
        for (var i = 0; i < bitmap.Pixels.Length; i += 4)
        {
            if (Math.Abs(bitmap.Pixels[i] - blue) <= tolerance &&
                Math.Abs(bitmap.Pixels[i + 1] - green) <= tolerance &&
                Math.Abs(bitmap.Pixels[i + 2] - red) <= tolerance)
                return true;
        }

        return false;
    }

    private sealed class OverflowPaintElement : UIElement
    {
        public Rect PaintRect { get; init; }

        public override void Paint(IRenderContext ctx)
        {
            ctx.FillRect(PaintRect, new SolidColorBrush(Color.Red));
        }
    }

    private sealed class TransformedColorElement : UIElement
    {
        public Color FillColor { get; set; }

        public override void Paint(IRenderContext ctx)
        {
            ctx.PushTransform(Matrix3x2.CreateTranslation(70, 20));
            ctx.FillRect(new Rect(0, 0, 30, 20), Brush.FromColor(FillColor));
            ctx.PopTransform();
        }
    }

    [Fact]
    public void ClearFillsAllPixels()
    {
        var ctx = CreateContext(10, 10);
        ctx.Clear(Color.Red);
        var bmp = ctx.GetBitmap();
        for (int i = 0; i < bmp.Pixels.Length; i += 4)
        {
            Assert.Equal(255, bmp.Pixels[i + 3]); // A
            Assert.Equal(0, bmp.Pixels[i]);     // B
            Assert.Equal(0, bmp.Pixels[i + 1]); // G
            Assert.Equal(255, bmp.Pixels[i + 2]); // R
        }
    }

    [Fact]
    public void FillRectOpaque()
    {
        var ctx = CreateContext(20, 20);
        ctx.Clear(Color.Black);
        ctx.FillRect(new Rect(5, 5, 10, 10), new SolidColorBrush(Color.White));
        var bmp = ctx.GetBitmap();
        // 中心像素应为白色
        var idx = 10 * bmp.Stride + 10 * 4;
        Assert.Equal(255, bmp.Pixels[idx + 3]);
        Assert.Equal(255, bmp.Pixels[idx]);
        Assert.Equal(255, bmp.Pixels[idx + 1]);
        Assert.Equal(255, bmp.Pixels[idx + 2]);
        // 角落像素应为黑色
        Assert.Equal(0, bmp.Pixels[0]);
        Assert.Equal(0, bmp.Pixels[1]);
        Assert.Equal(0, bmp.Pixels[2]);
    }

    [Fact]
    public void FillRectOpaqueCoversSimdTailPixels()
    {
        var ctx = CreateContext(37, 3);
        ctx.Clear(Color.Black);

        ctx.FillRect(new Rect(1, 1, 35, 1), new SolidColorBrush(Color.Blue));

        var bmp = ctx.GetBitmap();
        for (var x = 1; x < 36; x++)
        {
            var idx = bmp.Stride + x * 4;
            Assert.Equal(255, bmp.Pixels[idx]);
            Assert.Equal(0, bmp.Pixels[idx + 1]);
            Assert.Equal(0, bmp.Pixels[idx + 2]);
            Assert.Equal(255, bmp.Pixels[idx + 3]);
        }

        Assert.Equal(0, bmp.Pixels[bmp.Stride]);
        Assert.Equal(0, bmp.Pixels[bmp.Stride + 36 * 4]);
    }

    [Fact]
    public void FillRectSemiTransparent()
    {
        var ctx = CreateContext(10, 10);
        ctx.Clear(Color.Black);
        ctx.FillRect(new Rect(0, 0, 10, 10), new SolidColorBrush(255, 0, 0, 128));
        var bmp = ctx.GetBitmap();
        var idx = 5 * bmp.Stride + 5 * 4;
        // Black background (A=255) + 50% red = outA=255
        Assert.Equal(255, bmp.Pixels[idx + 3]);
        // R should be blended (~128)
        Assert.True(bmp.Pixels[idx + 2] > 100 && bmp.Pixels[idx + 2] < 200);
    }

    [Fact]
    public void FillRectSemiTransparentMatchesScalarBlendAcrossVectorAndTail()
    {
        const byte sourceRed = 201;
        const byte sourceGreen = 73;
        const byte sourceBlue = 29;
        const byte sourceAlpha = 137;
        var background = new Color(17, 91, 163, 255);
        var ctx = CreateContext(67, 1);
        ctx.Clear(background);

        ctx.FillRect(
            new Rect(0, 0, 67, 1),
            new SolidColorBrush(sourceRed, sourceGreen, sourceBlue, sourceAlpha));

        var inverseAlpha = 255 - sourceAlpha;
        var expectedBlue = BlendOpaqueDestination(sourceBlue, sourceAlpha, background.B, inverseAlpha);
        var expectedGreen = BlendOpaqueDestination(sourceGreen, sourceAlpha, background.G, inverseAlpha);
        var expectedRed = BlendOpaqueDestination(sourceRed, sourceAlpha, background.R, inverseAlpha);
        var bitmap = ctx.GetBitmap();
        for (var x = 0; x < bitmap.Width; x++)
        {
            var offset = x * 4;
            Assert.Equal(expectedBlue, bitmap.Pixels[offset]);
            Assert.Equal(expectedGreen, bitmap.Pixels[offset + 1]);
            Assert.Equal(expectedRed, bitmap.Pixels[offset + 2]);
            Assert.Equal(255, bitmap.Pixels[offset + 3]);
        }

        static byte BlendOpaqueDestination(byte source, byte sourceAlpha, byte destination, int inverseAlpha)
            => (byte)((source * sourceAlpha + destination * inverseAlpha + 127) / 255);
    }

    [Fact]
    public void FillEllipse()
    {
        var ctx = CreateContext(20, 20);
        ctx.Clear(Color.Black);
        ctx.FillGeometry(new EllipseGeometry(new Point(10, 10), 8, 8), new SolidColorBrush(Color.White));
        var bmp = ctx.GetBitmap();
        // 中心应为白色
        var idx = 10 * bmp.Stride + 10 * 4;
        Assert.Equal(255, bmp.Pixels[idx + 3]);
        // 角落应为黑色
        Assert.Equal(0, bmp.Pixels[0 + 2]);
    }

    [Fact]
    public void FillRoundedRect()
    {
        var ctx = CreateContext(20, 20);
        ctx.Clear(Color.Black);
        ctx.FillGeometry(new RoundedRectGeometry(new Rect(2, 2, 16, 16), 4, 4), new SolidColorBrush(Color.Red));
        var bmp = ctx.GetBitmap();
        // 中心应为红色
        var idx = 10 * bmp.Stride + 10 * 4;
        Assert.Equal(255, bmp.Pixels[idx + 2]); // R
    }

    [Fact]
    public void DrawRect()
    {
        var ctx = CreateContext(20, 20);
        ctx.Clear(Color.Black);
        ctx.DrawRect(new Rect(5, 5, 10, 10), Pen.FromColor(Color.White, 1));
        var bmp = ctx.GetBitmap();
        // 边框像素
        Assert.Equal(255, bmp.Pixels[5 * bmp.Stride + 5 * 4 + 3]);
        // 中心应为黑色（内部空）
        Assert.Equal(0, bmp.Pixels[10 * bmp.Stride + 10 * 4 + 2]);
    }

    [Fact]
    public void DrawLine()
    {
        var ctx = CreateContext(20, 20);
        ctx.Clear(Color.Black);
        var path = PathGeometry.Create()
            .MoveTo(new Point(2, 2))
            .LineTo(new Point(18, 18));
        ctx.DrawPath(path, Pen.FromColor(Color.White, 1));
        var bmp = ctx.GetBitmap();
        // 对角线中点应有像素
        var idx = 10 * bmp.Stride + 10 * 4;
        Assert.True(bmp.Pixels[idx + 3] > 0);
    }

    [Fact]
    public void EllipseAndDiagonalLineHaveAntialiasedEdges()
    {
        var ellipseContext = CreateContext(24, 24);
        ellipseContext.Clear(Color.Transparent);
        ellipseContext.FillGeometry(
            new EllipseGeometry(new Point(12, 12), 8, 8),
            new SolidColorBrush(Color.White));

        var lineContext = CreateContext(24, 24);
        lineContext.Clear(Color.Transparent);
        lineContext.DrawPath(
            PathGeometry.Create().MoveTo(new Point(3, 5)).LineTo(new Point(20, 16)),
            Pen.FromColor(Color.White, 2));

        Assert.Contains(AlphaValues(ellipseContext.GetBitmap()), alpha => alpha is > 0 and < 255);
        Assert.Contains(AlphaValues(lineContext.GetBitmap()), alpha => alpha is > 0 and < 255);
    }

    [Fact]
    public void FilledEllipseSupersamplesHighCurvatureRows()
    {
        var context = CreateContext(24, 24);
        context.Clear(Color.Transparent);
        context.FillGeometry(
            new EllipseGeometry(new Point(12, 12), 8, 8),
            new SolidColorBrush(Color.White));

        var bitmap = context.GetBitmap();
        Assert.InRange(AlphaAt(bitmap, 10, 4), 1, 254);
        Assert.Equal(AlphaAt(bitmap, 10, 4), AlphaAt(bitmap, 13, 4));
    }

    [Fact]
    public void TransformedEllipseUsesRotatedCoverage()
    {
        var context = CreateContext(48, 48);
        context.Clear(Color.Transparent);

        context.PushTransform(Matrix3x2.CreateRotation(MathF.PI / 4f, new Vector2(24, 24)));
        context.FillGeometry(
            new EllipseGeometry(new Point(24, 24), 16, 5),
            new SolidColorBrush(Color.White));
        context.PopTransform();

        var bitmap = context.GetBitmap();
        Assert.Equal(255, AlphaAt(bitmap, 24, 24));
        Assert.True(AlphaAt(bitmap, 16, 16) > 0);
        Assert.Equal(0, AlphaAt(bitmap, 8, 24));
    }

    [Fact]
    public void EllipseStrokeHasAntialiasedEdgesAndOpenCenter()
    {
        var context = CreateContext(32, 32);
        context.Clear(Color.Transparent);

        context.DrawGeometry(
            new EllipseGeometry(new Point(16, 16), 10, 8),
            Pen.FromColor(Color.White, 2));

        var bitmap = context.GetBitmap();
        var center = 16 * bitmap.Stride + 16 * 4;
        Assert.Equal(0, bitmap.Pixels[center + 3]);
        Assert.Contains(AlphaValues(bitmap), alpha => alpha is > 0 and < 255);
    }

    [Fact]
    public void EllipseStrokeSupersamplesHighCurvatureRows()
    {
        var context = CreateContext(32, 32);
        context.Clear(Color.Transparent);

        context.DrawGeometry(
            new EllipseGeometry(new Point(16, 16), 10, 8),
            Pen.FromColor(Color.White, 2));

        var bitmap = context.GetBitmap();
        var partialTopPixels = 0;
        for (var y = 5; y <= 8; y++)
            for (var x = 8; x <= 24; x++)
            {
                if (AlphaAt(bitmap, x, y) is > 0 and < 255)
                    partialTopPixels++;
            }

        Assert.True(partialTopPixels >= 4, $"Expected antialiased stroke pixels near the ellipse top, found {partialTopPixels}.");
    }

    [Fact]
    public void ThinDiagonalLineHasAntialiasedEdges()
    {
        var context = CreateContext(24, 24);
        context.Clear(Color.Transparent);
        context.DrawPath(
            PathGeometry.Create().MoveTo(new Point(3, 5)).LineTo(new Point(20, 16)),
            Pen.FromColor(Color.White, 1));

        Assert.Contains(AlphaValues(context.GetBitmap()), alpha => alpha is > 0 and < 255);
    }

    [Fact]
    public void FractionalHorizontalLineHasAntialiasedEdges()
    {
        var context = CreateContext(24, 12);
        context.Clear(Color.Transparent);
        context.DrawPath(
            PathGeometry.Create().MoveTo(new Point(3, 5.25f)).LineTo(new Point(20, 5.25f)),
            Pen.FromColor(Color.White, 1));

        Assert.Contains(AlphaValues(context.GetBitmap()), alpha => alpha is > 0 and < 255);
    }

    [Fact]
    public void TransformedRoundedRectScalesCornerRadius()
    {
        var context = CreateContext(80, 80);
        context.Clear(Color.Transparent);

        context.PushTransform(Matrix3x2.CreateScale(2));
        context.FillGeometry(
            new RoundedRectGeometry(new Rect(10, 10, 20, 20), 8, 8),
            new SolidColorBrush(Color.White));
        context.PopTransform();

        var bitmap = context.GetBitmap();
        Assert.Equal(0, AlphaAt(bitmap, 26, 21));
        Assert.True(AlphaAt(bitmap, 40, 21) > 0);
    }

    [Fact]
    public void TransformedPathScalesStrokeWidth()
    {
        var context = CreateContext(48, 48);
        context.Clear(Color.Transparent);

        context.PushTransform(Matrix3x2.CreateScale(2));
        context.DrawPath(
            PathGeometry.Create().MoveTo(new Point(4, 10)).LineTo(new Point(20, 10)),
            Pen.FromColor(Color.White, 4));
        context.PopTransform();

        var bitmap = context.GetBitmap();
        Assert.Equal(255, AlphaAt(bitmap, 24, 20));
        Assert.True(AlphaAt(bitmap, 24, 16) > 0);
        Assert.Equal(0, AlphaAt(bitmap, 24, 14));
    }

    [Fact]
    public void FilledPathStraightEdgesAreAntialiased()
    {
        var context = CreateContext(32, 32);
        context.Clear(Color.Transparent);
        context.FillPath(
            PathGeometry.Create()
                .MoveTo(new Point(5, 4))
                .LineTo(new Point(26, 11))
                .LineTo(new Point(17, 27))
                .Close(),
            new SolidColorBrush(Color.White));

        Assert.Contains(AlphaValues(context.GetBitmap()), alpha => alpha is > 0 and < 255);
    }

    [Fact]
    public void DiagonalLineCoverageRefreshesCachedLayerOpacity()
    {
        var context = CreateContext(28, 14);
        context.Clear(Color.Transparent);

        context.PushLayer(new Rect(0, 0, 14, 14), 0.5f);
        context.DrawPath(
            PathGeometry.Create().MoveTo(new Point(2, 2)).LineTo(new Point(10, 10)),
            Pen.FromColor(Color.White, 4));
        context.PopLayer();
        context.DrawPath(
            PathGeometry.Create().MoveTo(new Point(16, 2)).LineTo(new Point(24, 10)),
            Pen.FromColor(Color.White, 4));

        var bitmap = context.GetBitmap();
        Assert.InRange(AlphaAt(bitmap, 6, 6), 127, 128);
        Assert.Equal(255, AlphaAt(bitmap, 20, 6));
    }

    [Fact]
    public void RoundedRectFillLeavesCornersTransparent()
    {
        var context = CreateContext(32, 32);
        context.Clear(Color.Transparent);

        context.FillGeometry(
            new RoundedRectGeometry(new Rect(4, 4, 24, 24), 8, 8),
            new SolidColorBrush(Color.White));

        var bitmap = context.GetBitmap();
        Assert.Equal(0, AlphaAt(bitmap, 4, 4));
        Assert.Equal(255, AlphaAt(bitmap, 16, 16));
        Assert.True(AlphaAt(bitmap, 12, 4) > 0);
    }

    [Fact]
    public void RoundedRectStrokeDrawsCornerArcs()
    {
        var context = CreateContext(32, 32);
        context.Clear(Color.Transparent);

        context.DrawGeometry(
            new RoundedRectGeometry(new Rect(4, 4, 24, 24), 8, 8),
            Pen.FromColor(Color.White, 2));

        var bitmap = context.GetBitmap();
        Assert.Equal(0, AlphaAt(bitmap, 4, 4));
        Assert.True(AlphaAt(bitmap, 6, 6) > 0);
        Assert.Equal(0, AlphaAt(bitmap, 16, 16));
    }

    [Fact]
    public void WideRoundedRectStrokeSelectsFastPath()
    {
        var context = CreateContext(640, 80);
        context.Clear(Color.Transparent);
        var fastPathCount = context.RoundedRectStrokeFastPathCount;

        context.DrawGeometry(
            new RoundedRectGeometry(new Rect(8, 8, 600, 38), 6, 6),
            Pen.FromColor(Color.White, 2));

        Assert.Equal(fastPathCount + 1, context.RoundedRectStrokeFastPathCount);
    }

    [Fact]
    public void StyledViewUsesBorderRadiusForBackground()
    {
        var view = new View { Geometry = new Rect(4, 4, 24, 24) };
        view.Style.Set("background", "#ffffff");
        view.Style.Set("border-radius", "8px");
        var context = CreateContext(32, 32);
        context.Clear(Color.Transparent);

        view.Paint(context);

        var bitmap = context.GetBitmap();
        Assert.Equal(0, AlphaAt(bitmap, 4, 4));
        Assert.Equal(255, AlphaAt(bitmap, 16, 16));
    }

    [Fact]
    public void DisplayTreeRendersStyledBoxShadowOutsideElementGeometry()
    {
        var view = new View { Geometry = new Rect(20, 20, 30, 20) };
        view.Style.Set("background", "#ffffff");
        view.Style.Set("border-radius", "5px");
        view.Style.Set("box-shadow", "0 4px 8px rgba(0,0,0,0.5)");
        var context = CreateContext(80, 70);
        context.Clear(Color.Transparent);
        var tree = new DisplayTree();
        tree.BuildFrom(view);

        tree.Render(context);

        var bitmap = context.GetBitmap();
        Assert.Equal(255, AlphaAt(bitmap, 35, 30));
        Assert.InRange(AlphaAt(bitmap, 35, 47), 1, 254);
        Assert.Equal(0, AlphaAt(bitmap, 5, 5));
    }

    [Fact]
    public void OverflowHiddenKeepsRoundedComposerShadowCornersSubtle()
    {
        var parent = new View { Geometry = new Rect(20, 20, 160, 164) };
        parent.Style.Set("background", "#ffffff");
        parent.Style.Set("overflow", "hidden");
        var composer = new View { Geometry = new Rect(20, 20, 160, 124) };
        composer.Style.Set("background", "#ffffff");
        composer.Style.Set("border-radius", "16px");
        composer.Style.Set("box-shadow", "0 10px 28px rgba(15,23,42,0.09)");
        parent.Children.Add(composer);
        var context = CreateContext(200, 204);
        context.Clear(Color.White);
        var tree = new DisplayTree();
        tree.BuildFrom(parent);

        tree.Render(context);

        var bitmap = context.GetBitmap();
        AssertPixel(bitmap, 19, 28, 255, 255, 255, 255);
        Assert.InRange(bitmap.GetPixel(20, 28)[2], (byte)235, (byte)254);
        Assert.InRange(bitmap.GetPixel(20, 143)[2], (byte)235, (byte)254);
    }

    [Fact]
    public void DisplayTreeRendersMultipleStyledBoxShadowsInCssPaintOrder()
    {
        var view = new View { Geometry = new Rect(20, 20, 20, 20) };
        view.Style.Set("background", "#ffffff");
        view.Style.Set("box-shadow", "-10px 0 0 #ff0000, 10px 0 0 #0000ff");
        var context = CreateContext(60, 60);
        context.Clear(Color.Transparent);
        var tree = new DisplayTree();
        tree.BuildFrom(view);

        tree.Render(context);

        var bitmap = context.GetBitmap();
        AssertPixel(bitmap, 12, 30, 255, 0, 0, 255);
        AssertPixel(bitmap, 47, 30, 0, 0, 255, 255);

        view.Style.Set("box-shadow", "10px 0 0 #ff0000, 10px 0 0 #0000ff");
        tree.UpdateDirty();
        tree.Render(context);
        AssertPixel(bitmap, 47, 30, 255, 0, 0, 255);
    }

    private sealed class TestPopup(Rect bounds) : UIElement, IPopupElement
    {
        public bool IsPopupOpen => true;
        public Rect PopupBounds => bounds;
        public bool DismissOnPointerDownOutside => false;
        public bool CloseOnEscape => false;
        public bool ContainsPopupInteraction(Point point) => bounds.Contains(point);
        public bool HandlePopupKey(int keyCode, bool shift, bool control, bool alt) => false;
        public Point MapPointToContent(Point point) => point;
        public void ClosePopup() { }
        public Element? HitTestPopup(Point point) => bounds.Contains(point) ? this : null;
        public void PaintPopup(IRenderContext context) =>
            context.FillRect(bounds, new SolidColorBrush(Color.Red));
    }

    [Fact]
    public void DisplayTreeGenericallyPaintsBackgroundBorderAndOutline()
    {
        var element = new InsetPaintElement(Color.FromRgb(255, 255, 0), 6)
        {
            Geometry = new Rect(10, 10, 30, 24)
        };
        element.Style.Set("background-color", "#123456");
        element.Style.Set("border-width", "2px 3px 4px 5px");
        element.Style.Set("border-color", "#ff0000 #00ff00 #0000ff #ffffff");
        element.Style.Set("border-style", "solid none solid solid");
        element.Style.Set("outline", "2px solid #ff00ff");
        var context = CreateContext(54, 48);
        context.Clear(Color.Transparent);
        var tree = new DisplayTree();
        tree.BuildFrom(element);

        tree.Render(context);

        var bitmap = context.GetBitmap();
        AssertPixel(bitmap, 25, 20, 255, 255, 0, 255);
        AssertPixel(bitmap, 25, 10, 255, 0, 0, 255);
        AssertPixel(bitmap, 39, 20, 18, 52, 86, 255);
        AssertPixel(bitmap, 25, 33, 0, 0, 255, 255);
        AssertPixel(bitmap, 10, 20, 255, 255, 255, 255);
        AssertPixel(bitmap, 25, 8, 255, 0, 255, 255);
    }

    [Fact]
    public void DisplayTreePaintsOutlineAboveOverflowingChild()
    {
        var parent = new EmptyPaintElement { Geometry = new Rect(10, 10, 20, 20) };
        parent.Style.Set("outline", "4px solid #ff00ff");
        parent.Children.Add(new PaintFillElement(Color.Blue) { Geometry = new Rect(6, 6, 12, 12) });
        var context = CreateContext(36, 36);
        context.Clear(Color.Transparent);
        var tree = new DisplayTree();
        tree.BuildFrom(parent);

        tree.Render(context);

        AssertPixel(context.GetBitmap(), 12, 7, 255, 0, 255, 255);
    }

    [Fact]
    public void DisplayTreeAppliesParentOpacityOnceToTheWholeSubtree()
    {
        var parent = new PaintFillElement(Color.Red) { Geometry = new Rect(2, 2, 12, 8) };
        parent.Style.Set("opacity", "0.5");
        parent.Children.Add(new PaintFillElement(Color.Red) { Geometry = new Rect(12, 2, 8, 8) });
        var context = CreateContext(22, 12);
        context.Clear(Color.Transparent);
        var tree = new DisplayTree();
        tree.BuildFrom(parent);

        tree.Render(context);

        Assert.InRange(AlphaAt(context.GetBitmap(), 3, 4), 127, 128);
        Assert.InRange(AlphaAt(context.GetBitmap(), 13, 4), 127, 128);
        Assert.InRange(AlphaAt(context.GetBitmap(), 18, 4), 127, 128);
    }

    [Fact]
    public void DisplayTreeGenericallyPaintsBackgroundForElementsWithoutCustomPaint()
    {
        var element = new EmptyPaintElement { Geometry = new Rect(4, 4, 20, 16) };
        element.Style.Set("background", "rgb(18, 52, 86)");
        var context = CreateContext(28, 24);
        context.Clear(Color.Transparent);
        var tree = new DisplayTree();
        tree.BuildFrom(element);

        tree.Render(context);

        AssertPixel(context.GetBitmap(), 12, 10, 18, 52, 86, 255);
    }

    [Fact]
    public void DisplayTreeDoesNotDoublePaintExplicitViewBackground()
    {
        var view = new View { Geometry = new Rect(4, 4, 20, 16) };
        view.Style.Set("background", "#80ff0000");
        var context = CreateContext(28, 24);
        context.Clear(Color.Transparent);
        var tree = new DisplayTree();
        tree.BuildFrom(view);

        tree.Render(context);

        Assert.InRange(AlphaAt(context.GetBitmap(), 12, 10), 127, 128);
    }

    [Fact]
    public void DisplayTreePaintsUniformBorderFollowingBorderRadius()
    {
        var element = new EmptyPaintElement { Geometry = new Rect(4, 4, 24, 24) };
        element.Style.Set("border", "2px solid #ff0000");
        element.Style.Set("border-radius", "8px");
        var context = CreateContext(32, 32);
        context.Clear(Color.Transparent);
        var tree = new DisplayTree();
        tree.BuildFrom(element);

        tree.Render(context);

        var bitmap = context.GetBitmap();
        Assert.Equal(0, AlphaAt(bitmap, 4, 4));      // 外直角不应被边框覆盖
        AssertPixel(bitmap, 16, 4, 255, 0, 0, 255);  // 上边中点
        AssertPixel(bitmap, 4, 16, 255, 0, 0, 255);  // 左边中点
        Assert.True(AlphaAt(bitmap, 6, 6) > 0);      // 圆角弧上有描边
        Assert.Equal(0, AlphaAt(bitmap, 16, 16));    // 内部为空
    }

    [Fact]
    public void DisplayTreePaintsViewBorderAboveStyledBackground()
    {
        var view = new View { Geometry = new Rect(4, 4, 24, 24) };
        view.Style.Set("background", "#ffffff");
        view.Style.Set("border", "2px solid #ff0000");
        view.Style.Set("border-radius", "8px");
        var context = CreateContext(32, 32);
        context.Clear(Color.Transparent);
        var tree = new DisplayTree();
        tree.BuildFrom(view);

        tree.Render(context);

        var bitmap = context.GetBitmap();
        Assert.Equal(0, AlphaAt(bitmap, 4, 4));
        AssertPixel(bitmap, 16, 4, 255, 0, 0, 255);
        AssertPixel(bitmap, 4, 16, 255, 0, 0, 255);
        AssertPixel(bitmap, 16, 16, 255, 255, 255, 255);
    }

    [Fact]
    public void DisplayTreePaintsIndependentCssBorderRadiusCorners()
    {
        var element = new EmptyPaintElement { Geometry = new Rect(4, 4, 24, 24) };
        element.Style.Set("background", "#ffffff");
        element.Style.Set("border-radius", "12px 4px 8px 6px / 6px 8px 4px 10px");
        var context = CreateContext(32, 32);
        context.Clear(Color.Transparent);
        var tree = new DisplayTree();
        tree.BuildFrom(element);

        tree.Render(context);

        var bitmap = context.GetBitmap();
        Assert.Equal(0, AlphaAt(bitmap, 4, 4));
        Assert.Equal(0, AlphaAt(bitmap, 27, 4));
        Assert.Equal(0, AlphaAt(bitmap, 27, 27));
        Assert.Equal(0, AlphaAt(bitmap, 4, 27));
        AssertPixel(bitmap, 16, 4, 255, 255, 255, 255);
        AssertPixel(bitmap, 16, 27, 255, 255, 255, 255);
        AssertPixel(bitmap, 4, 16, 255, 255, 255, 255);
        AssertPixel(bitmap, 27, 16, 255, 255, 255, 255);
    }

    [Fact]
    public void DisplayTreeGenericallyPaintsOnlyDeclaredBorderEdge()
    {
        var element = new EmptyPaintElement { Geometry = new Rect(4, 4, 20, 16) };
        element.Style.Set("border-left-width", "3px");
        element.Style.Set("border-left-color", "#ff0000");
        var context = CreateContext(28, 24);
        context.Clear(Color.Transparent);
        var tree = new DisplayTree();
        tree.BuildFrom(element);

        tree.Render(context);

        AssertPixel(context.GetBitmap(), 4, 10, 255, 0, 0, 255);
        Assert.Equal(0, AlphaAt(context.GetBitmap(), 12, 4));
        Assert.Equal(0, AlphaAt(context.GetBitmap(), 23, 10));
        Assert.Equal(0, AlphaAt(context.GetBitmap(), 12, 19));
    }

    [Fact]
    public void GenericPainterDoesNotPaintAbsentBackgroundOrBorderFallbacks()
    {
        var element = new PaintFillElement(Color.Blue) { Geometry = new Rect(4, 4, 20, 20) };
        var context = CreateContext(28, 28);
        context.Clear(Color.Transparent);
        var tree = new DisplayTree();
        tree.BuildFrom(element);

        tree.Render(context);

        var bitmap = context.GetBitmap();
        AssertPixel(bitmap, 4, 4, 0, 0, 255, 255);
        AssertPixel(bitmap, 14, 14, 0, 0, 255, 255);
        Assert.Equal(0, AlphaAt(bitmap, 2, 2));
    }

    [Fact]
    public void VisibilityHiddenSuppressesOnlyTheHiddenElementsPaint()
    {
        var parent = new PaintFillElement(Color.Red) { Geometry = new Rect(0, 0, 40, 30) };
        parent.Style.Set("visibility", "hidden");
        var child = new PaintFillElement(Color.Blue) { Geometry = new Rect(10, 8, 12, 10) };
        child.Style.Set("visibility", "visible");
        parent.Children.Add(child);
        var context = CreateContext(40, 30);
        context.Clear(Color.Transparent);
        var tree = new DisplayTree();
        tree.BuildFrom(parent);

        tree.Render(context);

        var bitmap = context.GetBitmap();
        Assert.Equal(0, AlphaAt(bitmap, 2, 2));
        AssertPixel(bitmap, 12, 10, 0, 0, 255, 255);
        Assert.Same(child, parent.HitTest(new Point(12, 10)));
        Assert.Null(parent.HitTest(new Point(2, 2)));
    }

    [Fact]
    public void DisplayNoneIsExcludedFromPaintAndHitTesting()
    {
        var parent = new PaintFillElement(Color.Red) { Geometry = new Rect(0, 0, 40, 30) };
        parent.Style.Set("display", "none");
        var child = new PaintFillElement(Color.Blue) { Geometry = new Rect(10, 8, 12, 10) };
        parent.Children.Add(child);
        var context = CreateContext(40, 30);
        context.Clear(Color.Transparent);
        var tree = new DisplayTree();
        tree.BuildFrom(parent);

        tree.Render(context);

        Assert.All(AlphaValues(context.GetBitmap()), alpha => Assert.Equal(0, alpha));
        Assert.Null(parent.HitTest(new Point(12, 10)));
        Assert.Null(child.HitTest(new Point(12, 10)));
    }

    [Fact]
    public void DefaultMenuShadowIsVisibleOnWhiteBackground()
    {
        var root = new View { Geometry = new Rect(0, 0, 160, 120) };
        var menu = new Menu { Geometry = new Rect(0, 0, 80, 40) };
        root.Children.Add(menu);
        menu.OpenAt(new Point(30, 30));
        var context = CreateContext(160, 120);
        context.Clear(Color.White);
        var tree = new DisplayTree();
        tree.BuildFrom(root);

        tree.Render(context);

        var pixel = context.GetBitmap().GetPixel(70, 76);
        Assert.True(pixel[0] is >= 170 and <= 220 && pixel[1] is >= 170 and <= 220 && pixel[2] is >= 170 and <= 220,
            $"Expected visible menu shadow, got BGR=({pixel[0]},{pixel[1]},{pixel[2]})");
    }

    private static void AssertPixel(Bitmap bitmap, int x, int y, byte r, byte g, byte b, byte a)
    {
        var pixel = bitmap.GetPixel(x, y);
        Assert.Equal(b, pixel[0]);
        Assert.Equal(g, pixel[1]);
        Assert.Equal(r, pixel[2]);
        Assert.Equal(a, pixel[3]);
    }

    private static IEnumerable<byte> AlphaValues(Bitmap bitmap)
    {
        for (var i = 3; i < bitmap.Pixels.Length; i += 4)
            yield return bitmap.Pixels[i];
    }

    private static byte AlphaAt(Bitmap bitmap, int x, int y) => bitmap.Pixels[y * bitmap.Stride + x * 4 + 3];

    private static int FirstCoverageRow(RasterizedGlyph glyph)
    {
        for (var y = 0; y < glyph.Height; y++)
            for (var x = 0; x < glyph.Width; x++)
                if (glyph.Coverage[y * glyph.Stride + x] > 0)
                    return y;

        return 0;
    }

    private static int FirstInkY(Bitmap bitmap, int left, int width)
    {
        for (var y = 0; y < bitmap.Height; y++)
            for (var x = Math.Max(0, left); x < Math.Min(bitmap.Width, left + width); x++)
            {
                var pixel = bitmap.GetPixel(x, y);
                if (pixel[0] < 255 || pixel[1] < 255 || pixel[2] < 255)
                    return y;
            }

        return -1;
    }

    private sealed class PaintFillElement(Color color) : UIElement
    {
        public override void Paint(IRenderContext context) =>
            context.FillRect(Geometry, new SolidColorBrush(color));
    }

    private sealed class InsetPaintElement(Color color, float inset) : UIElement
    {
        public override void Paint(IRenderContext context) => context.FillRect(
            new Rect(
                Geometry.X + inset,
                Geometry.Y + inset,
                Math.Max(0, Geometry.Width - inset * 2),
                Math.Max(0, Geometry.Height - inset * 2)),
            new SolidColorBrush(color));
    }

    private sealed class EmptyPaintElement : UIElement { }

    private static int CountColorNear(Bitmap bitmap, Color color, int tolerance)
    {
        var count = 0;
        for (var i = 0; i < bitmap.Pixels.Length; i += 4)
        {
            if (Math.Abs(bitmap.Pixels[i] - color.B) <= tolerance &&
                Math.Abs(bitmap.Pixels[i + 1] - color.G) <= tolerance &&
                Math.Abs(bitmap.Pixels[i + 2] - color.R) <= tolerance &&
                bitmap.Pixels[i + 3] > 0)
                count++;
        }
        return count;
    }

    private sealed class TestSoftwareSurface : ISoftwareRenderSurface
    {
        private byte[][] _rows;
        private readonly int _stridePadding;

        public TestSoftwareSurface(int width, int height, int stride)
        {
            _stridePadding = stride - width * 4;
            Width = width;
            Height = height;
            Stride = stride;
            _rows = CreateRows(height, stride);
        }

        public int Width { get; private set; }
        public int Height { get; private set; }
        public int Stride { get; private set; }
        public byte[][] Rows => _rows;
        public IReadOnlyList<Rect>? LastDirtyRects { get; private set; }
        public int ResizeCount { get; private set; }
        public int DisposeCount { get; private set; }

        public Span<byte> GetRowSpan(int y) => _rows[y];

        public void Resize(int width, int height)
        {
            Width = width;
            Height = height;
            Stride = width * 4 + _stridePadding;
            _rows = CreateRows(height, Stride);
            ResizeCount++;
        }

        public void Present(IReadOnlyList<Rect>? dirtyRects) => LastDirtyRects = dirtyRects;

        public void Dispose() => DisposeCount++;

        private static byte[][] CreateRows(int height, int stride)
        {
            var rows = new byte[height][];
            for (var y = 0; y < rows.Length; y++) rows[y] = new byte[stride];
            return rows;
        }
    }

    [Fact]
    public void DrawText()
    {
        var ctx = CreateContext(100, 30);
        ctx.Clear(Color.Black);
        var layout = new TextLayout("HELLO", new Font("Segoe UI", 16f));
        ctx.DrawText(layout, new Point(5, 5), new SolidColorBrush(Color.White));
        var bmp = ctx.GetBitmap();
        // 应有白色像素
        var hasWhite = false;
        for (int i = 0; i < bmp.Pixels.Length; i += 4)
            if (bmp.Pixels[i + 3] > 0 && bmp.Pixels[i + 2] > 0) { hasWhite = true; break; }
        Assert.True(hasWhite);
    }

    [Fact]
    public void DrawTextUsesVisualOrderForMixedHebrewAndLatin()
    {
        using var context = CreateContext(180, 40);
        using var expectedContext = CreateContext(180, 40);
        context.Clear(Color.Black);
        expectedContext.Clear(Color.Black);
        context.DrawText(
            new TextLayout("A אבג 123", new Font("Segoe UI", 18)),
            new Point(4, 4),
            new SolidColorBrush(Color.White));
        expectedContext.DrawText(
            new TextLayout("A גבא 123", new Font("Segoe UI", 18))
            {
                Direction = BidiDirection.Ltr,
                UnicodeBidi = BidiTextMode.BidiOverride
            },
            new Point(4, 4),
            new SolidColorBrush(Color.White));

        var bitmap = context.GetBitmap();
        Assert.Equal(expectedContext.GetBitmap().Pixels, bitmap.Pixels);
    }

    [Fact]
    public void ClipRect()
    {
        var ctx = CreateContext(20, 20);
        ctx.Clear(Color.Black);
        ctx.PushClip(new Rect(5, 5, 10, 10));
        ctx.FillRect(new Rect(0, 0, 20, 20), new SolidColorBrush(Color.White));
        ctx.PopClip();
        var bmp = ctx.GetBitmap();
        // 裁剪区内为白色
        Assert.Equal(255, bmp.Pixels[10 * bmp.Stride + 10 * 4 + 3]);
        // 裁剪区外为黑色
        Assert.Equal(0, bmp.Pixels[0 + 2]);
    }

    [Fact]
    public void DrawImage()
    {
        var ctx = CreateContext(20, 20);
        ctx.Clear(Color.Black);
        var src = new Bitmap(10, 10);
        for (int i = 0; i < src.Pixels.Length; i += 4)
        {
            src.Pixels[i] = 255;     // B
            src.Pixels[i + 1] = 0;   // G
            src.Pixels[i + 2] = 0;   // R
            src.Pixels[i + 3] = 255; // A
        }
        ctx.DrawImage(src, new Rect(0, 0, 10, 10));
        var bmp = ctx.GetBitmap();
        Assert.Equal(255, bmp.Pixels[5 * bmp.Stride + 5 * 4]);     // B
        Assert.Equal(255, bmp.Pixels[5 * bmp.Stride + 5 * 4 + 3]); // A
    }

    [Fact]
    public void DrawImageUnscaledOpaqueClipsAndCopiesRows()
    {
        var ctx = CreateContext(6, 4);
        ctx.Clear(Color.Black);
        var src = new Bitmap(4, 3);
        for (var y = 0; y < src.Height; y++)
            for (var x = 0; x < src.Width; x++)
            {
                var idx = y * src.Stride + x * 4;
                src.Pixels[idx] = (byte)(10 + x);
                src.Pixels[idx + 1] = (byte)(20 + y);
                src.Pixels[idx + 2] = 30;
                src.Pixels[idx + 3] = 255;
            }

        ctx.DrawImage(src, new Rect(4, 1, 4, 3));

        var bmp = ctx.GetBitmap();
        var copied = 2 * bmp.Stride + 5 * 4;
        Assert.Equal(11, bmp.Pixels[copied]);
        Assert.Equal(21, bmp.Pixels[copied + 1]);
        Assert.Equal(30, bmp.Pixels[copied + 2]);
        Assert.Equal(255, bmp.Pixels[copied + 3]);

        Assert.Equal(0, bmp.Pixels[2 * bmp.Stride + 3 * 4]);
    }

    [Fact]
    public void DrawImageUnscaledSemiTransparentBlendsRows()
    {
        var ctx = CreateContext(4, 4);
        ctx.Clear(Color.Black);
        var src = new Bitmap(2, 2);
        for (var i = 0; i < src.Pixels.Length; i += 4)
        {
            src.Pixels[i] = 0;
            src.Pixels[i + 1] = 0;
            src.Pixels[i + 2] = 255;
            src.Pixels[i + 3] = 128;
        }

        ctx.DrawImage(src, new Rect(1, 1, 2, 2));

        var bmp = ctx.GetBitmap();
        var idx = bmp.Stride + 4;
        // Straight BGRA: alpha-128 red over opaque black contributes R=128, A=255.
        Assert.Equal(new byte[] { 0, 0, 128, 255 }, bmp.Pixels.AsSpan(idx, 4).ToArray());
    }

    [Fact]
    public void DrawImageScaledHonorsRectangularClip()
    {
        var ctx = CreateContext(8, 8);
        ctx.Clear(Color.Black);
        var src = new Bitmap(2, 2);
        for (var i = 0; i < src.Pixels.Length; i += 4)
        {
            src.Pixels[i + 2] = 255;
            src.Pixels[i + 3] = 255;
        }

        ctx.PushClip(new Rect(2, 3, 3, 2));
        ctx.DrawImage(src, new Rect(0, 0, 8, 8));
        ctx.PopClip();

        var bitmap = ctx.GetBitmap();
        Assert.Equal(255, bitmap.Pixels[3 * bitmap.Stride + 2 * 4 + 2]);
        Assert.Equal(0, bitmap.Pixels[2 * bitmap.Stride + 2 * 4 + 2]);
        Assert.Equal(0, bitmap.Pixels[3 * bitmap.Stride + 5 * 4 + 2]);
    }
}
