using System.Runtime.CompilerServices;
using Square.Platform.Wayland;

namespace Square.Platform.Generated;

internal static class WaylandPlatformPackageRegistration
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register()
    {
        if (System.OperatingSystem.IsLinux() && !System.OperatingSystem.IsAndroid())
            PlatformRegistry.RegisterDefault(new WaylandPlatformFactory());
    }
#pragma warning restore CA2255
}
