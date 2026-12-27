using Avalonia;
using AcerHelper.Infrastructure;
using AcerHelper.UI;
using AcerHelper.Application;
using AcerHelper.Infrastructure.Vendors.Generic;

namespace AcerHelper.Bootstrap;

internal static class Program
{
    // One live app per user. The OS half is in Bootstrap/SingleInstance.*: a named mutex on Windows, an exclusive
    // flock on Linux (named mutexes are not cross-process on Unix). A self-update restart is covered by the short
    // retry inside Acquire, so the outgoing instance can let go before the new one starts.
    [STAThread]
    public static void Main(string[] args)
    {
        using var single = SingleInstance.Acquire();
        if (single == null) return;

        // Check after taking the mutex: a waiting watchdog can race tray Exit.
        if (!SessionExit.ShouldStart(args.Contains(AppArgs.Startup))) return;
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    private static AppBuilder BuildAvaloniaApp()
        => PlatformSetup.Configure(
            AppBuilder.Configure<App>()
                         .UsePlatformDetect()
                         .LogToTrace()
                         .With(new Win32PlatformOptions
                         {
                             WinUICompositionBackdropCornerRadius = 12f
                         }));
}
