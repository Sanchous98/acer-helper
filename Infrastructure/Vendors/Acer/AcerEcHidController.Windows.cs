using HidSharp;

namespace AcerHelper.Infrastructure.Vendors.Acer;

// Windows transport for the Acer EC controller: HidSharp over the Win32 HID API, same shape as
// EneHidController.Windows.cs. Enumeration by VID/PID plus the feature-report length picks the right interface:
// this device exposes nine collections and only the vendor one (usage page 0xFF05) has 65-byte feature reports
// — the others report 0, 3, 4 or 6 — so the length alone is unambiguous. Lazily opened.
internal sealed partial class AcerEcHidController
{
    private HidDevice? _device;
    private HidStream? _stream;

    private partial bool OpenTransport()
    {
        _device = FindDevice();
        return _device != null;
    }

    // Runs on the controller's writer thread (never the UI thread — see AcerEcHidController.Apply). The
    // synchronous SetFeature can block on a contended HID-over-I2C bus; that only stalls the worker. On any
    // failure drop the stream so the next write re-opens a fresh handle.
    private partial bool WriteFeature(byte[] report)
    {
        if (_device == null) return false;
        try
        {
            (_stream ??= _device.Open()).SetFeature(report);
            return true;
        }
        catch { _stream?.Dispose(); _stream = null; return false; }
    }

    // SEND-then-GET: SetFeature pushes the request, GetFeature reads the reply back. Called from the caller's
    // slow pool schedule (inside the controller's _ioGate), never the UI thread and never the writer thread's
    // cadence — SetFeature/GetFeature are synchronous on the shared HID-over-I2C bus and can block. On any
    // failure drop the stream so the next call re-opens a fresh handle, exactly as WriteFeature does.
    private partial bool ReadFeature(byte[] send, byte[] reply)
    {
        if (_device == null) return false;
        try
        {
            var stream = _stream ??= _device.Open();
            stream.SetFeature(send);
            if (send[3] == 0x0A && send[4] == 0) Thread.Sleep(90);
            stream.GetFeature(reply);
            return true;
        }
        catch { _stream?.Dispose(); _stream = null; return false; }
    }

    private static HidDevice? FindDevice()
    {
        try
        {
            foreach (var d in DeviceList.Local.GetHidDevices(VID, PID))
                try { if (d.GetMaxFeatureReportLength() == FeatureLen) return d; }
                catch { /* skip interfaces we can't query */ }
        }
        catch { /* no device */ }
        return null;
    }

    private partial void CloseTransport() => _stream?.Dispose();

    internal void LightingTransaction(Action operation)
    {
        lock (_ioGate)
        {
            lock (_gate) { if (_stopping) throw new ObjectDisposedException(nameof(AcerEcHidController)); }
            operation();
        }
    }

    // Query, apply and verify without interleaving another EC request.
    internal bool SetLightingTimer(byte? seconds = null)
    {
        lock (_ioGate)
        {
            byte[] Query()
            {
                var reply = new byte[FeatureLen];
                reply[0] = Frame;
                return ReadFeature(AcerEcLightingTimer.Query(), reply) ? reply : [];
            }
            var before = Query();
            var set = seconds is byte duration ? AcerEcLightingTimer.WithTimeout(before, duration)
                                              : AcerEcLightingTimer.Reapply(before);
            if (set == null) return false;
            var ack = new byte[FeatureLen];
            ack[0] = Frame;
            if (!ReadFeature(set, ack) || !ack.AsSpan().StartsWith((ReadOnlySpan<byte>)[Frame, 0, ReplyAccepted, 10, 0]))
                return false;
            var after = Query();
            return AcerEcLightingTimer.Reapply(after) is { } actual && actual.SequenceEqual(set);
        }
    }
}
