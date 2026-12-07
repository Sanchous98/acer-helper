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
            EnsureBlurRule();
        }
        catch { /* positioning is a preference; never let it stop the app */ }
    }

    /// <summary>KWin's blur effect is what gives the translucent Wayland surface its acrylic. A window rule
    /// forces blur for this app; the rule is kept in kwinrulesrc, so it survives restarts, and is marked by a
    /// Description so this method can update it without touching the user's own rules. Written through
    /// kwriteconfig6, not by editing KConfig's file directly: a direct write made KWin discard the whole file
    /// on reconfigure.</summary>
    private static void EnsureBlurRule()
    {
        var config = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "kwinrulesrc");
        var lines = File.Exists(config) ? File.ReadAllLines(config).ToList() : [];
        var sections = ParseSections(lines);
        var rule = sections.FirstOrDefault(s => s.Lines.Any(l => l.Trim() == "Description=Acer Helper acrylic blur"));
        if (rule.Header is not null
            && rule.Lines.Any(l => l.Trim() == "blur=true")
            && rule.Lines.Any(l => l.Trim() == "blurrule=1"))
            return;   // already installed; rewriting a live rule makes KWin discard the file
        var id = rule.Header?.Trim('[', ']');
        if (id is null)
        {
            var max = 0;
            foreach (var s in sections)
                if (s.Header is { } h && int.TryParse(h.Trim('[', ']'), out var n) && n > max) max = n;
            id = (max + 1).ToString();
        }

        var keys = new (string Key, string Value)[]
        {
            ("Description", "Acer Helper acrylic blur"),
            ("wmclass", "AcerHelper"),
            ("wmclassmatch", "1"),
            ("types", "1"),
            ("blur", "true"),
            ("blurrule", "1"),
        };
        foreach (var (key, value) in keys) KWrite(id, key, value);
        var count = sections.Count(s => s.Header is { } h && int.TryParse(h.Trim('[', ']'), out _));
        if (rule.Header is null) count++;
        KWrite("General", "count", Math.Max(1, count).ToString());
        // KWin can rewrite kwinrulesrc from its own cache on reconfigure; giving KConfig a moment to settle
        // before asking KWin to reload keeps the freshly written rule (measured: an immediate reconfigure
        // emptied the file, a 300 ms pause did not).
        Thread.Sleep(300);
        Reconfigure();
    }

    private static void KWrite(string group, string key, string value)
    {
        var psi = new ProcessStartInfo("kwriteconfig6")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("--file");
        psi.ArgumentList.Add("kwinrulesrc");
        psi.ArgumentList.Add("--group");
        psi.ArgumentList.Add(group);
        psi.ArgumentList.Add("--key");
        psi.ArgumentList.Add(key);
        psi.ArgumentList.Add(value);
        using var p = Process.Start(psi);
        p?.WaitForExit(1500);
    }

    private static List<(string? Header, List<string> Lines)> ParseSections(List<string> lines)
    {
        var sections = new List<(string?, List<string>)>();
        List<string>? current = null;
        foreach (var line in lines)
        {
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                current = [];
                sections.Add((line, current));
            }
            else
            {
                if (current is null) { current = []; sections.Add((null, current)); }
                current.Add(line);
            }
        }
        return sections;
    }

    private static void Reconfigure()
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
        psi.ArgumentList.Add("/KWin");
        psi.ArgumentList.Add("org.kde.KWin");
        psi.ArgumentList.Add("reconfigure");
        using var p = Process.Start(psi);
        p?.WaitForExit(1500);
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
