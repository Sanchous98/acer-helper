using System.Diagnostics;

namespace AcerHelper.Infrastructure.Vendors.Generic;

/// <summary>The app's half of the privileged NVIDIA-offset helper. NVML's Set*ClkVfOffset entry points need
/// root (or CAP_SYS_ADMIN) and no udev rule can change that, so the app stages two integers in a request file
/// the helper's systemd path unit watches, then reads the status the helper writes back. The helper verifies
/// its own NVML read-back before saying ok, so Ok is an observed fact rather than "the file was written".</summary>
internal static class GpuOffsetHelper
{
    internal const string RequestPath = "/var/lib/acer-helper/gpu-oc";
    internal const string StatusPath = "/var/lib/acer-helper/gpu-oc.status";
    private const string HelperPath = "/usr/local/libexec/acer-helper-gpu-oc";
    private const string PathUnitPath = "/etc/systemd/system/acer-helper-gpu-oc.path";

    /// <summary>Both the helper and its path unit must be present; a bare script would accept requests and
    /// never run.</summary>
    internal static bool Installed => File.Exists(HelperPath) && File.Exists(PathUnitPath);

    internal enum Result { Ok, Failed, Timeout }

    /// <summary>Stage one request atomically. The rename is what the path unit's PathChanged watches.</summary>
    internal static bool Request(int coreMhz, int memMhz, out string nonce, out string? error)
    {
        nonce = Guid.NewGuid().ToString("N");
        try
        {
            var dir = Path.GetDirectoryName(RequestPath)!;
            var tmp = Path.Combine(dir, $".gpu-oc.{Environment.ProcessId}.{nonce}");
            File.WriteAllText(tmp, $"{nonce} {coreMhz} {memMhz}\n");
            File.Move(tmp, RequestPath, overwrite: true);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"cannot write {RequestPath}: {ex.Message}";
            return false;
        }
    }

    internal static Result Wait(string nonce, TimeSpan timeout, out string? error)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        while (Stopwatch.GetTimestamp() < deadline)
        {
            try
            {
                if (File.Exists(StatusPath))
                {
                    var parts = File.ReadAllText(StatusPath).Trim()
                        .Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && parts[0] == nonce)
                    {
                        if (parts[1] == "ok") { error = null; return Result.Ok; }
                        error = parts.Length >= 3 ? parts[2] : "the helper reported an error";
                        return Result.Failed;
                    }
                }
            }
            catch (IOException) { /* the helper may be replacing the file */ }
            catch (UnauthorizedAccessException) { /* and it may not be readable yet */ }
            Thread.Sleep(50);
        }
        error = "the GPU offset helper did not answer — check that acer-helper-gpu-oc.path is enabled";
        return Result.Timeout;
    }
}
