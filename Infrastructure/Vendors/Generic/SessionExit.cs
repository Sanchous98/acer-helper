namespace AcerHelper.Infrastructure.Vendors.Generic;

internal static class SessionExit
{
#if WINDOWS
    [System.Runtime.InteropServices.DllImport("advapi32.dll")]
    private static extern bool GetTokenInformation(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token,
        int informationClass, [System.Runtime.InteropServices.Out] byte[] data, int length, out int required);

    internal static string? CurrentLogon()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        // TOKEN_STATISTICS starts with TokenId followed by AuthenticationId (two LUIDs).
        var data = new byte[64];
        return GetTokenInformation(identity.AccessToken, 10, data, data.Length, out var size) && size >= 16
            ? Convert.ToHexString(data, 8, 8) : null;
    }
#endif
    internal static bool AllowLaunch(bool scheduled, string logon, string? stopped, Action clear)
    {
        if (stopped != logon) return true;
        if (scheduled) return false;
        clear();
        return true;
    }

    internal static void RecordExit() => Check(exit: true, scheduled: false);
    internal static bool ShouldStart(bool scheduled) => Check(exit: false, scheduled);

    private static bool Check(bool exit, bool scheduled)
    {
#if WINDOWS
        try
        {
            // AuthenticationId survives lock/unlock. Volatile storage prevents
            // a reused ID after reboot matching an old exit.
            var logon = CurrentLogon();
            if (logon == null) return true;
            const string path = @"Software\AcerHelper\TrayExit";
            using var key = exit
                ? Microsoft.Win32.Registry.CurrentUser.CreateSubKey(path, true, Microsoft.Win32.RegistryOptions.Volatile)
                : Microsoft.Win32.Registry.CurrentUser.OpenSubKey(path, writable: !scheduled);
            if (key == null) return true;
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var name = process.SessionId.ToString();
            if (exit) key.SetValue(name, logon);
            else return AllowLaunch(scheduled, logon, key.GetValue(name) as string, () => key.DeleteValue(name, false));
        }
        catch (Exception e) { System.Diagnostics.Trace.WriteLine(e); }
#endif
        return true;
    }
}
