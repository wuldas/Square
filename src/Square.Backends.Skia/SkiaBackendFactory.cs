using Square.Graphics;

namespace Square.Backends.Skia;

public sealed class SkiaBackendFactory : IRenderBackendFactory, ITextLayoutProviderSource
{
    public string Name => "Skia";
    public ITextLayoutProvider TextLayoutProvider => SkiaRegistration.TextMetricsProvider;

    public IRenderContext CreateContext(RenderContextCreateInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        TextMetrics.RegisterProvider(SkiaRegistration.TextMetricsProvider);
        return new SkiaRenderContext(info.CanvasSize, info.DpiScale, info.PresentFrame);
    }
}
