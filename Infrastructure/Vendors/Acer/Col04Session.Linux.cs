using System.IO;
using System.Runtime.InteropServices;
using AcerHelper.Infrastructure;
using Microsoft.Win32.SafeHandles;
using static AcerHelper.Infrastructure.Vendors.Acer.AcerCol04Lighting;

namespace AcerHelper.Infrastructure.Vendors.Acer;

// Linux transport for the COL04 collection on Acer 1025:174B. One hidraw node carries all collections of the
// physical HID device, so the right node is found by matching the parent HID_ID and then checking the report
// descriptor for the COL04 collection (usage page FF00 / usage 02, report ID 0B, 3-byte feature, 42-byte
// input/output). Feature reports use HIDIOCSFEATURE/HIDIOCGFEATURE; the 42-byte exchange is a raw write/read on
// the same node. See docs/col04-lighting.md.
internal sealed partial class Col04Session
{
    private const int FeatureLen = 3;
    private const int ReceiveBufferSize = 256;
    private const int TimeoutMs = 1500;

    internal static partial string? Find()
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories("/sys/class/hidraw"))
            {
                var uevent = Path.Combine(dir, "device", "uevent");
                if (!AcerEcHidController.IsAcerNode(uevent)) continue;
                byte[] descriptor;
                try { descriptor = ReadDescriptor(Path.Combine(dir, "device", "report_descriptor")); }
                catch { continue; }
                if (!MatchesDescriptor(descriptor)) continue;
                return $"/dev/{Path.GetFileName(dir)}";
            }
        }
        catch { /* no hidraw class -> no device */ }
        return null;
    }

    internal partial void Send(byte[][] reports, Action prepare)
    {
        if (Faulted) throw new IOException("COL04 disabled after cleanup failure.");
        var path = Find() ?? throw new IOException("Missing COL04");
        lock (HardwareSerial.Gate)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite,
                bufferSize: 1);
            var handle = stream.SafeFileHandle;
            var signature = new byte[FeatureLen];
            signature[0] = Signature[0];
            GetFeature(handle, signature);
            if (!Signature.SequenceEqual(signature))
                throw new IOException("Unexpected COL04 signature");
            prepare();
            Run(reports, frame => SetFeature(handle, frame),
                request => Exchange(handle, request), Thread.Sleep);
        }
    }

    // sysfs reports the descriptor's st_size as 4096 while the attribute is a short synthetic file; File.ReadAllBytes
    // tries to read st_size bytes and throws EndOfStreamException. Read to EOF instead.
    private static byte[] ReadDescriptor(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static void SetFeature(SafeFileHandle handle, byte[] frame)
    {
        if (frame.Length != FeatureLen || IoctlSet(handle, FeatureRequest(0x06, (uint)frame.Length), frame) < 0)
            throw new IOException("COL04 feature failed");
    }

    private static void GetFeature(SafeFileHandle handle, byte[] frame)
    {
        if (frame.Length != FeatureLen || IoctlGet(handle, FeatureRequest(0x07, (uint)frame.Length), frame) < 0)
            throw new IOException("COL04 feature failed");
    }

    // _IOC(READ|WRITE, 'H', nr, len): report ID is byte 0 in both directions, as HIDIOCGFEATURE/HIDIOCSFEATURE
    // expect on hidraw.
    private static uint FeatureRequest(uint nr, uint len)
        => 0xC0000000u | (len << 16) | ('H' << 8) | nr;

    private static void Exchange(SafeFileHandle handle, byte[] request)
    {
        var fd = handle.DangerousGetHandle().ToInt32();
        if (!WriteReport(fd, request)) throw new IOException("COL04 write failed");
        var deadline = Environment.TickCount64 + TimeoutMs;
        var reply = new byte[ReceiveBufferSize];
        var attempts = 0;
        while (attempts < 4)
        {
            if (!WaitReadable(fd, deadline)) break;
            var count = ReadReport(fd, reply);
            if (count < 0) throw new IOException("COL04 read failed");
            var length = (int)count;
            // Other collections on the same hidraw node (hotkeys, EC replies) share the input queue. They are
            // not this exchange's answer; ignore them and keep waiting inside the same deadline.
            if (length != ReportLength || reply[0] != Signature[0]) continue;
            attempts++;
            switch (Classify(request, reply.AsSpan(0, length)))
            {
                case Reply.Accepted: return;
                case Reply.Unrelated: continue;
                default: throw new IOException("COL04 rejected or malformed reply");
            }
        }
        throw new IOException("No matching COL04 echo");
    }

    private static bool WriteReport(int fd, byte[] request)
    {
        while (true)
        {
            var n = Write(fd, request, (nuint)request.Length);
            if (n == request.Length) return true;
            if (n < 0 && Marshal.GetLastPInvokeError() == 4) continue;   // EINTR
            return false;   // a partial write would be a different report, not a retry
        }
    }

    private static nint ReadReport(int fd, byte[] buffer)
    {
        while (true)
        {
            var n = Read(fd, buffer, (nuint)buffer.Length);
            if (n < 0 && Marshal.GetLastPInvokeError() == 4) continue;   // EINTR
            return n;
        }
    }

    private static bool WaitReadable(int fd, long deadline)
    {
        while (true)
        {
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) return false;
            var fds = new PollFd[] { new() { fd = fd, events = PollIn } };
            var ready = Poll(fds, 1, (int)Math.Min(remaining, int.MaxValue));
            if (ready > 0) return (fds[0].revents & PollIn) != 0;
            if (ready == 0) return false;
            if (Marshal.GetLastPInvokeError() != 4) return false;   // EINTR retries until the deadline
        }
    }

    private const short PollIn = 0x0001;

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int fd;
        public short events;
        public short revents;
    }

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int IoctlSet(SafeFileHandle fd, nuint request, [In] byte[] data);

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int IoctlGet(SafeFileHandle fd, nuint request, [In, Out] byte[] data);

    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    private static partial nint Read(int fd, [Out] byte[] buffer, nuint count);

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    private static partial nint Write(int fd, [In] byte[] buffer, nuint count);

    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static partial int Poll([In, Out] PollFd[] fds, nuint nfds, int timeout);
}
