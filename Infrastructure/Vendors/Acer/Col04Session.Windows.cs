using System.IO;
using System.Runtime.InteropServices;
using HidSharp;
using Microsoft.Win32.SafeHandles;
using static AcerHelper.Infrastructure.Vendors.Acer.AcerCol04Lighting;

namespace AcerHelper.Infrastructure.Vendors.Acer;

internal sealed partial class Col04Session
{
    [DllImport("hid.dll")]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr data);
    [DllImport("hid.dll")]
    private static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr data, [Out] ushort[] caps);
    [DllImport("hid.dll")]
    private static extern bool HidD_GetFeature(SafeFileHandle handle, [In, Out] byte[] data, int length);
    [DllImport("hid.dll")]
    private static extern bool HidD_SetFeature(SafeFileHandle handle, byte[] data, int length);

    internal static partial string? Find() => DeviceList.Local
        .GetHidDevices(AcerEcHidController.VID, AcerEcHidController.PID)
        .Select(d => d.DevicePath)
        .FirstOrDefault(p => p.Contains("&COL04#", StringComparison.OrdinalIgnoreCase));

    internal partial void Send(byte[][] reports, Action prepare)
    {
        if (Faulted) throw new IOException("COL04 disabled after cleanup failure.");
        foreach (var name in new[] { "OpenRGB", "AcerLightingService", "SignalRGB" })
        {
            var processes = System.Diagnostics.Process.GetProcessesByName(name);
            foreach (var process in processes) process.Dispose();
            if (processes.Length != 0) throw new IOException($"Lighting in use by {name}");
        }
        using var stream = new FileStream(Find() ?? throw new IOException("Missing COL04"),
            FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, true);
        var handle = stream.SafeFileHandle;
        if (!HidD_GetPreparsedData(handle, out var data)) throw new IOException("Missing COL04 descriptor");
        try
        {
            var caps = new ushort[32];
            if (HidP_GetCaps(data, caps) != 0x110000 || caps[0] != Usage || caps[1] != UsagePage ||
                caps[2] != ReportLength || caps[3] != ReportLength || caps[4] != Signature.Length)
                throw new IOException("Unexpected COL04 descriptor");
        }
        finally { HidD_FreePreparsedData(data); }
        byte[] signature = [Signature[0], 0, 0];
        if (!HidD_GetFeature(handle, signature, signature.Length) || !Signature.SequenceEqual(signature))
            throw new IOException("Unexpected COL04 signature");
        prepare();
        // Do not let normal process shutdown abandon an open service session.
        var worker = Thread.CurrentThread;
        var background = worker.IsBackground;
        worker.IsBackground = false;
        try
        {
            LastRead = null;
            Run(reports, frame =>
            {
                if (!HidD_SetFeature(handle, frame, frame.Length)) throw new IOException("COL04 feature failed");
            }, request =>
            {
                var value = Exchange(stream, request);
                if (request[5] == 1) LastRead = value;
            }, Thread.Sleep, transferDelay: 5);
        }
        finally { worker.IsBackground = background; }
    }

    internal static byte Exchange(Stream stream, byte[] request)
    {
        using var deadline = new CancellationTokenSource(1500);
        // Overlapped FileStream returns a source-backed ValueTask. GetResult
        // on it can throw while I/O is still pending, even during Leave.
        stream.WriteAsync(request.AsMemory(), deadline.Token).AsTask().GetAwaiter().GetResult();
        var reply = new byte[ReportLength];
        for (var i = 0; i < 4; i++)
        {
            var count = stream.ReadAsync(reply.AsMemory(), deadline.Token).AsTask().GetAwaiter().GetResult();
            switch (Classify(request, reply.AsSpan(0, count)))
            {
                case Reply.Accepted: return reply[6];
                case Reply.Unrelated: continue;
                default: throw new IOException("COL04 rejected or malformed reply");
            }
        }
        throw new IOException("No matching COL04 echo");
    }
}
