using System.IO;
using static AcerHelper.Infrastructure.Vendors.Acer.AcerCol04Lighting;

namespace AcerHelper.Infrastructure.Vendors.Acer;

// The COL04 session protocol is the same on every OS: open the feature exchange, enter, one transfer per
// report, leave, close. The per-OS partials supply the device lookup, the feature calls and the report
// exchange. See docs/col04-lighting.md.
internal sealed partial class Col04Session
{
    internal bool Faulted { get; private set; }
    internal byte? LastRead { get; private set; }

    internal void Run(byte[][] reports, Action<byte[]> feature, Action<byte[]> exchange, Action<int> delay,
        int transferDelay = 20)
    {
        if (Faulted) throw new IOException("COL04 cleanup failed in a previous session.");
        bool left = true, closed = false;
        try
        {
            feature(OpenFeature());
            delay(30);
            left = false;
            try
            {
                exchange(Enter());
                foreach (var report in reports)
                {
                    delay(transferDelay);
                    exchange(report);
                }
            }
            finally
            {
                delay(20);
                exchange(Leave());
                left = true;
            }
        }
        finally
        {
            try { feature(CloseFeature()); closed = true; }
            finally { Faulted = !left || !closed; }
        }
    }

    // Implemented per OS: find the COLLECTION node, open it, verify the descriptor/signature, run the
    // session, and exchange one report with a bounded reply wait.
    internal static partial string? Find();
    internal partial void Send(byte[][] reports, Action prepare);
}
