using Avalonia;

namespace AcerHelper.UI;

internal static partial class PlatformSetup
{
    /// <summary>Use the native Wayland backend when WAYLAND_DISPLAY names a live compositor; otherwise
    /// keep the X11 backend UsePlatformDetect already configured. UseWaylandWithFallback does the probe
    /// itself, so a stale WAYLAND_DISPLAY in an X11-only session still starts on X11.</summary>
    private static partial AppBuilder Apply(AppBuilder builder) => builder.UseWaylandWithFallback();
}
