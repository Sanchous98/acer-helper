using Avalonia;

namespace AcerHelper.UI;

internal static partial class PlatformSetup
{
    /// <summary>Use the native Wayland backend when WAYLAND_DISPLAY names a live compositor; otherwise
    /// keep the X11 backend UsePlatformDetect already configured. UseWaylandWithFallback does the probe
    /// itself, so a stale WAYLAND_DISPLAY in an X11-only session still starts on X11.
    ///
    /// ForceDrawnDecorations suppresses KWin's server-side decoration negotiation: the flyout is a borderless
    /// card and the compositor must not wrap it in a title bar (measured on KDE Wayland — the default SSD
    /// frame is the one the app never draws on X11/Windows).</summary>
    private static partial AppBuilder Apply(AppBuilder builder)
    {
#pragma warning disable AVALONIA_WAYLAND_FORCE_CSD // experimental by design; it is the only way to suppress KWin SSD
        builder = builder.With(new WaylandPlatformOptions
        {
            AppId = "AcerHelper",
            ForceDrawnDecorations = true
        });
#pragma warning restore AVALONIA_WAYLAND_FORCE_CSD
        return builder.UseWaylandWithFallback();
    }
}
