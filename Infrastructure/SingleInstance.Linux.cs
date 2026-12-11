using System.Runtime.InteropServices;
using System.Threading;

namespace AcerHelper.Infrastructure;

internal static partial class SingleInstance
{
    // Linux x86_64/aarch64 values; the file is selected only for the non-Windows TFM.
    private const int ORdwr = 0x2;
    private const int OCreat = 0x40;
    private const int OCloexec = 0x80000;
    private const int Mode0600 = 0x180;
    private const int LockEx = 2;
    private const int LockNb = 4;
    private const int LockUn = 8;

    [DllImport("libc", SetLastError = true)]
    private static extern int open(string path, int flags, int mode);

    [DllImport("libc", SetLastError = true)]
    private static extern int flock(int fd, int operation);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    private static partial IDisposable? AcquireCore()
    {
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AcerHelper", "acer-helper.lock");

        try { Directory.CreateDirectory(Path.GetDirectoryName(path)!); } catch { /* open will report it */ }

        var fd = open(path, ORdwr | OCreat | OCloexec, Mode0600);
        if (fd < 0) return null;

        var deadline = DateTime.UtcNow + Wait;
        while (flock(fd, LockEx | LockNb) != 0)
        {
            if (DateTime.UtcNow >= deadline)
            {
                close(fd);
                return null;
            }
            Thread.Sleep(100);
        }

        return new Handle(() =>
        {
            flock(fd, LockUn);
            close(fd);
        });
    }
}
