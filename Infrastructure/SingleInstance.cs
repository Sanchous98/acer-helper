using System.Threading;

namespace AcerHelper.Infrastructure;

/// <summary>One live Acer Helper per user. The mechanism is OS-specific: a named mutex on Windows, an exclusive
/// <c>flock</c> on the lock file on Linux. The Linux half exists because .NET named mutexes are not shared between
/// processes on Unix — the old guard used one on both OSes, so two AppImages could run side by side and each poll
/// and re-apply profiles. The lock is held for the whole process lifetime and released by the kernel on exit or
/// crash; a launch during a self-update restart retries for a few seconds, so the outgoing instance can let go.</summary>
internal static partial class SingleInstance
{
    private const string Name = "AcerHelper_SingleInstance_8F1C";

    /// <summary>How long a second launch waits for the outgoing instance during a self-update restart.</summary>
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    /// <summary>Acquire the one-instance lock, or return null when another live instance owns it. The returned
    /// handle must stay alive for the whole application lifetime.</summary>
    public static IDisposable? Acquire() => AcquireCore();

    private static partial IDisposable? AcquireCore();

    /// <summary>The release action is the OS half's, wrapped so both halves dispose exactly once.</summary>
    private sealed class Handle(Action release) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            release();
        }
    }
}
