using System.Diagnostics;
using System.IO;

namespace AcerHelper.UI;

/// <summary>KDE Wayland has no client-side toplevel positioning: the compositor places the window, and the
/// protocol offers no request to move it. The flyout is anchored to the bottom-right on X11/Windows by
/// <see cref="MainWindow.Reanchor"/>; on KDE Wayland this installs a tiny KWin script that does the same from
/// the compositor's side. It is best-effort and KDE-only: a missing busctl/KWin, a non-KDE desktop or an X11
/// session just leaves the compositor's own placement in charge.</summary>
internal static class KdePlacement
{
    private const string ScriptId = "acer-helper-position";

    internal static void Install()
    {
        if (!OperatingSystem.IsLinux()) return;
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))) return;
        if (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP")?.Contains("KDE", StringComparison.OrdinalIgnoreCase) != true)
            return;

        try
        {
            var source = Path.Combine(AppContext.BaseDirectory, "kwin", ScriptId);
            if (!Directory.Exists(source)) return;

            var target = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local", "share", "kwin", "scripts", ScriptId);
            CopyDirectory(source, target);

            var main = Path.Combine(target, "code", "main.js");
            Run("unloadScript", main);
            Run("loadScript", main);
            Run("start", null);
        }
        catch { /* positioning is a preference; never let it stop the app */ }
    }

    private static void Run(string method, string? argument)
    {
        var psi = new ProcessStartInfo("busctl")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("--user");
        psi.ArgumentList.Add("call");
        psi.ArgumentList.Add("org.kde.KWin");
        psi.ArgumentList.Add("/Scripting");
        psi.ArgumentList.Add("org.kde.kwin.Scripting");
        psi.ArgumentList.Add(method);
        if (argument != null)
        {
            psi.ArgumentList.Add("s");
            psi.ArgumentList.Add(argument);
        }

        using var p = Process.Start(psi);
        p?.WaitForExit(1500);
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var destination = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }
}
