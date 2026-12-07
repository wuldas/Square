namespace Square.Platform.Wayland;

/// <summary>通过 SDL2 的 Wayland 视频驱动创建 Linux 桌面窗口。</summary>
public sealed class WaylandPlatformFactory : IPlatformFactory
{
    /// <inheritdoc/>
    public string Name => "Wayland";

    /// <inheritdoc/>
    public IPlatformHost CreateHost(PlatformHostCreateInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (!OperatingSystem.IsLinux() || OperatingSystem.IsAndroid())
            throw new PlatformNotSupportedException("The Wayland host requires desktop Linux.");
        return new WaylandHost(info);
    }
}
