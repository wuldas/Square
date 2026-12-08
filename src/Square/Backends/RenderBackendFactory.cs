using System.Globalization;
using Square.Graphics;
using Square.Text;

namespace Square.Backends;

/// <summary>Software CPU 光栅后端工厂。</summary>
public sealed class RenderBackendFactory : IRenderBackendFactory, ITextLayoutProviderSource
{
    /// <summary>后端名称。</summary>
    public string Name => "Software";

    /// <summary>使用 Blend2D 设计单位排版与无 hinting 的解析覆盖率。默认读取应用的 Square.Software.Blend2DText 开关。</summary>
    public bool UseBlend2DText { get; init; } = AppContext.TryGetSwitch("Square.Software.Blend2DText", out var enabled) && enabled;

    /// <summary>Blend2D 文本使用单色字形覆盖率的最大设备字号（含边界）。默认 0，始终平滑。</summary>
    public float AliasedTextMaxDevicePixels { get; init; } = ReadDeviceSize("Square.Software.AliasedTextMaxDevicePixels");

    /// <summary>使用 C# Skia 风格灰度掩码绘制 Blend2D 排版字形的最大设备字号，含边界。默认 0。</summary>
    public float SkiaTextMaxDevicePixels { get; init; } = ReadDeviceSize("Square.Software.SkiaTextMaxDevicePixels");

    private static float ReadDeviceSize(string key) => float.TryParse(AppContext.GetData(key) as string,
        CultureInfo.InvariantCulture, out var size) && float.IsFinite(size) ? size : 0;

    /// <inheritdoc/>
    public ITextLayoutProvider TextLayoutProvider => UseBlend2DText ? OpenTypeTextLayoutProvider.Blend2D : OpenTypeTextLayoutProvider.Shared;

    /// <summary>创建软件渲染上下文。</summary>
    public IRenderContext CreateContext(RenderContextCreateInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        var dpiScale = float.IsFinite(info.DpiScale) && info.DpiScale > 0 ? info.DpiScale : 1f;
        var width = (int)Math.Ceiling(info.CanvasSize.Width * dpiScale);
        var height = (int)Math.Ceiling(info.CanvasSize.Height * dpiScale);
        var surface = info.SoftwareSurface ?? new BitmapSoftwareRenderSurface(
            Math.Max(1, width), Math.Max(1, height), info.PresentFrame);
        try
        {
            if (surface.Width != Math.Max(1, width) || surface.Height != Math.Max(1, height))
                surface.Resize(Math.Max(1, width), Math.Max(1, height));
            return new RenderContext(surface, info.CanvasSize, dpiScale, UseBlend2DText, AliasedTextMaxDevicePixels, SkiaTextMaxDevicePixels);
        }
        catch
        {
            surface.Dispose();
            throw;
        }
    }
}
