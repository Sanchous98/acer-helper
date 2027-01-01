using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace AcerHelper.Infrastructure.Vendors.Generic;

// Handle-based instead of thread-based: start, readback and teardown can
// run on different workers. Do not keep the screen on or alter a power plan.
internal sealed class IdleSleepRequest : IDisposable
{
    private const uint SimpleString = 1, SystemRequired = 1;
    private readonly SafeFileHandle _handle;
    private IdleSleepRequest(SafeFileHandle handle) => _handle = handle;

    [StructLayout(LayoutKind.Sequential)]
    private struct ReasonContext
    {
        public uint Version, Flags;
        public IntPtr SimpleReasonString;
        // Reserve the rest of REASON_CONTEXT's detailed-reason union.
        public uint ReasonId, StringCount;
        public IntPtr ReasonStrings;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle PowerCreateRequest(ref ReasonContext reason);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerSetRequest(SafeFileHandle handle, uint type);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerClearRequest(SafeFileHandle handle, uint type);

    internal static IdleSleepRequest? TryAcquire(string reason)
    {
        var context = new ReasonContext { Flags = SimpleString, SimpleReasonString = Marshal.StringToHGlobalUni(reason) };
        try
        {
            var handle = PowerCreateRequest(ref context);
            if (!handle.IsInvalid && PowerSetRequest(handle, SystemRequired)) return new(handle);
            System.Diagnostics.Trace.WriteLine($"Windows power request failed: {Marshal.GetLastWin32Error()}");
            handle.Dispose();
            return null;
        }
        finally { Marshal.FreeHGlobal(context.SimpleReasonString); }
    }

    public void Dispose()
    {
        if (_handle.IsClosed) return;
        try { PowerClearRequest(_handle, SystemRequired); }
        finally { _handle.Dispose(); }
    }
}
