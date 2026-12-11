using System.Threading;

namespace AcerHelper.Infrastructure;

internal static partial class SingleInstance
{
    private static partial IDisposable? AcquireCore()
    {
        var mutex = new Mutex(initiallyOwned: true, Name, out var isNew);
        if (!isNew)
        {
            // The outgoing instance may still be releasing during a self-update restart.
            try
            {
                if (!mutex.WaitOne(Wait))
                {
                    mutex.Dispose();
                    return null;
                }
            }
            catch (AbandonedMutexException)
            {
                // The previous owner died without releasing; this thread now owns the mutex.
            }
        }

        return new Handle(() =>
        {
            try { mutex.ReleaseMutex(); } catch { /* already abandoned */ }
            mutex.Dispose();
        });
    }
}
