using System.Runtime.CompilerServices;

namespace AcerHelper.Tests;

/// <summary>THE LINUX AUTOSTART IS A WATCHDOG, NOT A LOGIN-ONLY .desktop. The file is excluded from this project's
/// TFM, so the claims are read from its source: a systemd user service that restarts a crash, a timer whose script
/// starts that service when the app's heartbeat is stale, and a launch path taken from $APPIMAGE rather than the
/// temporary mount Environment.ProcessPath reports. A drift back to a .desktop entry would satisfy the "autostart"
/// row in the UI and leave the app dead after a crash or a reboot — the failure these rows exist to catch.</summary>
public class AutostartLinuxWiringTests
{
    private static string Root([CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    private static string LinuxSource()
        => File.ReadAllText(Path.Combine(Root(),
            "Infrastructure", "Vendors", "Generic", "Autostart.Linux.cs"));

    [Fact]
    public void TheWatchdogRestartsTheAppThroughASystemdService()
    {
        var source = LinuxSource();
        Assert.Contains("Restart=on-failure", source, StringComparison.Ordinal);
        Assert.Contains("OnUnitInactiveSec=1min", source, StringComparison.Ordinal);
        Assert.Contains("systemctl --user start", source, StringComparison.Ordinal);
        Assert.Contains("acer-helper.service", source, StringComparison.Ordinal);
    }

    [Fact]
    public void TheWatchdogUsesTheAppsHeartbeatRatherThanPgrep()
    {
        var source = LinuxSource();
        Assert.Contains("gate-stats.log", source, StringComparison.Ordinal);
        Assert.Contains("HeartbeatFresh", source, StringComparison.Ordinal);

        // The class comment explains why pgrep is wrong; only the executable lines must be free of it.
        var code = string.Join("\n", source.Split('\n').Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
        Assert.DoesNotContain("pgrep", code, StringComparison.Ordinal);
    }

    [Fact]
    public void TheLaunchPathIsTheStableAppImageNotTheTemporaryMount()
    {
        var source = LinuxSource();
        Assert.Contains("AppImageUpdater.AppImagePath", source, StringComparison.Ordinal);
        Assert.Contains("LegacyDesktop", source, StringComparison.Ordinal);
        Assert.Contains("File.Delete", source, StringComparison.Ordinal);
    }
}
