using Avalonia.Controls;

namespace AcerHelper.UI;

/// <summary>Which Linux windowing backend this window is actually on. The native Wayland backend's
/// platform handle has no XID descriptor; X11's is "XID". A Wayland toplevel's position belongs to the
/// compositor, so the corner-anchoring and the XWayland scaling compensation must not run there.</summary>
internal static class PlatformInfo
{
    internal static bool IsWayland(Window window)
        => OperatingSystem.IsLinux()
           && string.IsNullOrEmpty(window.TryGetPlatformHandle()?.HandleDescriptor);
}
