using System.Diagnostics;
using System.IO;
using AcerHelper.Application;
using AcerHelper.Infrastructure;

namespace AcerHelper.Infrastructure.Vendors.Generic;

// Run at login and keep alive by systemd USER units. This is the Linux analogue of the Windows Task Scheduler
// watchdog, split into the two jobs Windows' one task does:
//
//   * acer-helper.service      the app itself: --startup, Restart=on-failure/RestartSec=2. While systemd owns the
//                             process a crash is restarted within seconds.
//   * acer-helper-watchdog     a one-shot script on a user timer. It reads the app's own heartbeat (gate-stats.log,
//                             written once a minute by the refresh poll). A stale heartbeat means the app died
//                             outside the service (a manual launch, a previous session, a self-update that exited
//                             0), and the script starts acer-helper.service. A fresh heartbeat means the app is
//                             running, so the timer is a no-op. pgrep is deliberately not used: the AppImage runtime
//                             parent can outlive the app child (observed stuck in fuse_dev_do_read), so it would
//                             report a dead app as alive.
//
// WHY THE OLD .desktop IS GONE. It only fired at login (a crash stayed gone until the next logon), and on an
// AppImage Environment.ProcessPath is the temporary FUSE mount (/tmp/.mount_*/AcerHelper), which disappears when
// the app exits — the autostart breakage this file replaces. The units are generated with the stable path from
// $APPIMAGE (AppImageUpdater.AppImagePath); a legacy .desktop is removed/migrated.
public sealed partial class Autostart
{
    private const string TimerName = "acer-helper-watchdog.timer";
    private const string WatchdogServiceName = "acer-helper-watchdog.service";
    private const string AppServiceName = "acer-helper.service";
    private const string WatchdogScriptName = "acer-helper-watchdog.sh";
    private const string RunScriptName = "acer-helper-run.sh";

    /// <summary>The heartbeat is written once a minute; 90 s tolerates one missed write and still restarts an app
    /// that a user launched by hand (not via the service) within about a minute and a half.</summary>
    private static readonly TimeSpan HeartbeatFresh = TimeSpan.FromSeconds(90);

    private static string ConfigDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AcerHelper");

    private static string UnitDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "systemd", "user");

    private static string AppService => Path.Combine(UnitDir, AppServiceName);
    private static string WatchdogService => Path.Combine(UnitDir, WatchdogServiceName);
    private static string UnitTimer => Path.Combine(UnitDir, TimerName);

    private static string DataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "acer-helper");

    private static string RunScript => Path.Combine(DataDir, RunScriptName);
    private static string WatchdogScript => Path.Combine(DataDir, WatchdogScriptName);
    private static string ScriptPath => WatchdogScript;
    private static string HeartbeatPath => Path.Combine(ConfigDir, "gate-stats.log");

    private static string LegacyDesktop => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "autostart", "acer-helper.desktop");

    /// <summary>The stable launch path: the running .AppImage (from $APPIMAGE) when there is one, otherwise the
    /// installed executable. Never the temporary AppImage mount — that is the old autostart bug.</summary>
    private static string LaunchPath => AppImageUpdater.AppImagePath ?? ExePath;

    /// <summary>Whether a launch path can honestly be registered: an AppImage has a stable file, and an installed
    /// binary is not the `dotnet` host of a development run (which would need the DLL argument to work).</summary>
    private static bool CanRegister =>
        AppImageUpdater.IsAppImage
        || !Path.GetFileNameWithoutExtension(LaunchPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase);

    public partial string Label => "power.autostart_linux";

    public partial bool IsEnabled()
        => File.Exists(UnitTimer) && Run("--user is-enabled " + TimerName).exit == 0;

    public partial bool SetEnabled(bool enable)
    {
        try
        {
            return enable ? Enable() : Disable();
        }
        catch { return false; }
    }

    private static bool Enable()
    {
        if (!CanRegister) return false;

        Directory.CreateDirectory(UnitDir);
        Directory.CreateDirectory(DataDir);

        File.WriteAllText(RunScript, $"""
            #!/bin/sh
            exec {Sh(LaunchPath)} {AppArgs.Startup}
            """);
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(RunScript,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        File.WriteAllText(WatchdogScript, $"""
            #!/bin/sh
            LOG={Sh(HeartbeatPath)}
            now=$(date +%s)
            last=$(stat -c %Y "$LOG" 2>/dev/null || echo 0)
            if [ $((now - last)) -lt {HeartbeatFresh.TotalSeconds:0} ]; then exit 0; fi
            exec systemctl --user start {AppServiceName}
            """);
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(WatchdogScript,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        File.WriteAllText(AppService, $"""
            [Unit]
            Description=Acer Helper
            After=graphical-session.target
            PartOf=graphical-session.target

            [Service]
            Type=simple
            ExecStart={RunScript}
            Restart=on-failure
            RestartSec=2

            [Install]
            WantedBy=graphical-session.target
            """);

        File.WriteAllText(WatchdogService, $"""
            [Unit]
            Description=Acer Helper watchdog
            After=graphical-session.target
            PartOf=graphical-session.target

            [Service]
            Type=oneshot
            ExecStart={WatchdogScript}
            """);

        File.WriteAllText(UnitTimer, """
            [Unit]
            Description=Keep Acer Helper running

            [Timer]
            OnStartupSec=10s
            OnUnitInactiveSec=1min
            AccuracySec=5s

            [Install]
            WantedBy=timers.target
            """);

        // The old login-only entry (and its mount-path Exec) must not race the units.
        try { File.Delete(LegacyDesktop); } catch { /* best-effort */ }

        Run("--user daemon-reload");
        // Enable for the next login; do NOT --now the app service while this instance is already running — the
        // single-instance guard would make it exit 0 and leave systemd with nothing to supervise. The timer takes
        // over once the heartbeat is stale (or immediately if the app is restarted by a crash that systemd saw).
        Run("--user enable " + AppServiceName);
        var enable = Run("--user enable --now " + TimerName);
        // A transient enable failure must not turn an already-enabled timer into "off" in the UI.
        return enable.exit == 0 || Run("--user is-enabled " + TimerName).exit == 0;
    }

    private static bool Disable()
    {
        Run("--user disable --now " + TimerName);
        // disable, not stop: turning autostart off removes the watchdog but must not kill a running session app.
        Run("--user disable " + AppServiceName);
        foreach (var path in new[] { AppService, WatchdogService, UnitTimer, RunScript, WatchdogScript, LegacyDesktop })
            try { File.Delete(path); } catch { /* best-effort */ }
        Run("--user daemon-reload");
        return true;
    }

    /// <summary>Heal an entry an older build left behind: a legacy .desktop (login-only, and on an AppImage it named
    /// the temporary mount) is migrated to the units; an enabled timer whose run/ watchdog scripts name a different
    /// app path is rewritten (an AppImage moved or replaced, or the old mount path). A disabled timer is left
    /// alone — the user turned autostart off.</summary>
    public void EnsureCurrent()
    {
        try
        {
            if (File.Exists(LegacyDesktop) && !File.Exists(UnitTimer))
            {
                SetEnabled(true);
                return;
            }
            if (!IsEnabled()) return;

            var expected = Sh(LaunchPath);
            if (!File.Exists(RunScript) || !File.Exists(WatchdogScript) || !File.Exists(AppService)
                || !File.ReadAllText(RunScript).Contains("exec " + expected, StringComparison.Ordinal)
                || !File.ReadAllText(WatchdogScript).Contains(AppServiceName, StringComparison.Ordinal))
                SetEnabled(true);
        }
        catch { /* best-effort at startup */ }
    }

    /// <summary>A shell single-quoted word: apostrophes are the one character single quotes cannot contain, so they
    /// are closed, escaped and reopened. Paths under $HOME can legally contain spaces and quotes.</summary>
    private static string Sh(string value) => "'" + value.Replace("'", "'\\''") + "'";

    private static (int exit, string output) Run(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("systemctl", args)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(5000);
            return (p.ExitCode, output);
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }
}
