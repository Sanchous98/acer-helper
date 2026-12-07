using Avalonia;

namespace AcerHelper.UI;

/// <summary>The one platform-selection decision, split by OS through the repository's *.Linux.cs /
/// *.Windows.cs file convention. Linux adds the native Wayland backend on top of UsePlatformDetect and
/// keeps X11 only as the fallback for a session with no compositor; Windows is a no-op.</summary>
internal static partial class PlatformSetup
{
    internal static AppBuilder Configure(AppBuilder builder) => Apply(builder);

    private static partial AppBuilder Apply(AppBuilder builder);
}
