using Square.Backends.Vulkan;
using Square.Graphics;
using Square.Text.Glyph;
using Square.Platform;
#if PLATFORM_WIN32
using Square.Platform.Win32;
#elif PLATFORM_X11
using Square.Platform.X11;
#elif PLATFORM_WAYLAND
using Square.Platform.Wayland;
#endif
using Xunit;

namespace Square.Backends.Conformance.Tests;

public sealed class RealVulkanGpuConformanceTests
{
    [Fact]
    [Trait("Category", "RealVulkanGpu")]
    public void WindowedContextPresentsAndReadsBackPixels()
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable("SQUARE_RUN_REAL_VULKAN_GPU_CONFORMANCE"),
                "1",
                StringComparison.Ordinal))
            return;

        var platformFactory = CreatePlatformFactory();

        Environment.SetEnvironmentVariable("SQUARE_VULKAN_READBACK", "1");
        Environment.SetEnvironmentVariable("SQUARE_VULKAN_MSAA", "1");
        RenderBackendRegistry.Register(new VulkanBackendFactory());

        using var host = platformFactory.CreateHost(new PlatformHostCreateInfo
        {
            Title = "Square Vulkan conformance",
            Width = 64,
            Height = 48,
            RenderBackend = "Vulkan"
        });
        host.Show();

        using var context = host.CreateRenderContext();
        var info = Assert.IsAssignableFrom<IVulkanRenderContextInfo>(context);
        Assert.False(string.IsNullOrWhiteSpace(info.DeviceInfo.Name));
        Assert.NotEqual(0u, info.DeviceInfo.ApiVersion);
        Assert.Equal(1u, info.ColorSampleCount);
        Assert.True(info.ReadbackEnabled);
        Assert.False(context.SupportsPartialRendering);
        var source = Assert.IsAssignableFrom<IRenderBitmapSource>(context);
        Assert.True(source.IsCaptureAvailable);

        context.Clear(Color.White);
        context.FillRect(
            new Rect(
                context.CanvasSize.Width / 4,
                context.CanvasSize.Height / 4,
                context.CanvasSize.Width / 2,
                context.CanvasSize.Height / 2),
            Brush.FromColor(Color.Red));
        context.Present();
        host.ShowAfterFirstFrame();

        using var bitmap = source.CaptureBitmap();
        AssertPixel(bitmap, 1, 1, 255, 255, 255, 255);
        AssertPixel(bitmap, bitmap.Width / 2, bitmap.Height / 2, 255, 0, 0, 255);

        var font = new Font("sans-serif", 24);
        var note = new System.Text.Rune(0x1f3b5);
        if (new SystemGlyphRasterizer().Rasterize(font, note) is { Width: > 0, Height: > 0 })
        {
            context.Clear(Color.White);
            context.DrawText(new TextLayout(note.ToString(), font), new Point(4, 4), Brush.FromColor(Color.Black));
            context.Present();
            using var textBitmap = source.CaptureBitmap();
            Assert.Contains(Enumerable.Range(0, textBitmap.Width * textBitmap.Height),
                index => textBitmap.Pixels[index * 4] < 128);
        }
    }

    private static void AssertPixel(Bitmap bitmap, int x, int y, byte r, byte g, byte b, byte a)
    {
        var pixel = bitmap.GetPixel(x, y);
        Assert.Equal(b, pixel[0]);
        Assert.Equal(g, pixel[1]);
        Assert.Equal(r, pixel[2]);
        Assert.Equal(a, pixel[3]);
    }

    [Fact]
    [Trait("Category", "RealVulkanGpu")]
    public void SubpixelGlyphPagesSurviveMultipleFramesAndOffscreenLayers()
    {
        if (Environment.GetEnvironmentVariable("SQUARE_RUN_REAL_VULKAN_GPU_CONFORMANCE") != "1") return;
        Environment.SetEnvironmentVariable("SQUARE_VULKAN_READBACK", "1");
        Environment.SetEnvironmentVariable("SQUARE_VULKAN_MSAA", "1");
        var factory = new VulkanBackendFactory();
        RenderBackendRegistry.Register(factory);
        using var scope = TextLayoutProviderContext.Push(factory.TextLayoutProvider);
        using var host = CreatePlatformFactory().CreateHost(new PlatformHostCreateInfo
        {
            Title = "Square Vulkan glyph pages", Width = 720, Height = 650, RenderBackend = "Vulkan",
            TitleStyle = Square.Hosting.TitleStyle.Hidden, BorderStyle = Square.Hosting.BorderStyle.None
        });
        host.Show();
        using var context = host.CreateRenderContext();
        var text = string.Concat(Enumerable.Range(33, 94).Select(value => (char)value));
        var layout = new TextLayout(text, new Font("sans-serif", 80)) { MaxSize = new Size(680, 800) };
        Assert.True(layout.TryGetAuthoritativeSnapshot(out _));
        var source = (IRenderBitmapSource)context;
        Draw(0);
        host.ShowAfterFirstFrame();
        using var expected = source.CaptureBitmap();
        Assert.Contains((byte)0, expected.Pixels);
        for (var phase = 1; phase <= 4; phase++) Draw(phase % 4);
        using var replay = source.CaptureBitmap();
        Assert.True(expected.Pixels.AsSpan().SequenceEqual(replay.Pixels));

        void Draw(int phase)
        {
            context.Clear(Color.White);
            context.PushLayer(new Rect(Point.Zero, context.CanvasSize), 1);
            context.DrawText(layout, new Point(phase * 0.25f / context.DpiScale, 1), Brush.FromColor(Color.Black));
            context.PopLayer();
            context.Present();
        }
    }

    private static IPlatformFactory CreatePlatformFactory()
    {
#if PLATFORM_WIN32
        return new Win32PlatformFactory();
#elif PLATFORM_X11
        return new X11PlatformFactory();
#elif PLATFORM_WAYLAND
        return new WaylandPlatformFactory();
#else
        throw new PlatformNotSupportedException("Real Vulkan conformance requires Win32, X11 or Wayland.");
#endif
    }
}
