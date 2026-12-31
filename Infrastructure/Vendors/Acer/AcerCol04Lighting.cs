using AcerHelper.Domain;
using AcerHelper.Infrastructure.Vendors.Generic;

namespace AcerHelper.Infrastructure.Vendors.Acer;

/// <summary>
/// Offline report codec for Nitro AN18-61, BIOS 1.53 / EC 1.08. No device access.
/// See docs/col04-lighting.md for session ordering and recovery requirements.
/// Each operation returns the ordered Output reports BETWEEN Enter and Leave.
/// </summary>
internal static class AcerCol04Lighting
{
    internal const ushort UsagePage = 0xFF00, Usage = 2;
    internal const int ReportLength = 42;
    private const byte Id = 0x0B, Address = 0xCE, Transfer = 0x14;

    internal enum Animation : byte
    {
        Breathing = 0xC3, Neon = 0xC4, Wave = 0xC5, Shifting = 0xD7,
        Zoom = 0xC9, Meteor = 0xD1, Twinkling = 0xD9
    }

    internal enum BarMode : byte { Static = 0xA0, Breathing = 0xA1, Neon = 0xA2 }
    internal enum Direction : byte { Right = 1, Left = 2 }
    internal enum Reply { Invalid, Unrelated, Rejected, Accepted }

    // Restrict queries to lighting fields actually read on this machine.
    internal enum Field : ushort
    {
        FirstRed = 0x80F2, FirstGreen = 0x80F3, FirstBlue = 0x80F4,
        ActiveMode = 0x80E1, Brightness = 0x80FE, ActiveDirection = 0x81FD, ActiveSpeed = 0x81FE,
        SavedSpeed = 0x848E, SavedMode = 0x8490, SavedDirection = 0x8514, UseSavedSpeed = 0x850B
    }

    internal static ReadOnlySpan<byte> Signature => [Id, 0x70, 0x41];
    internal static byte[] OpenFeature() => [Id, 0x70, 0];
    internal static byte[] CloseFeature() => [Id, 0x70, 1];
    internal static byte[] Enter() => Frame(0x13, []);
    internal static byte[] Leave() => Frame(0x15, []);

    private static byte[] Frame(byte command, ReadOnlySpan<byte> payload, byte readLength = 0)
    {
        var report = new byte[ReportLength];
        report[0] = Id;
        report[1] = command;
        report[3] = Address;
        report[4] = (byte)payload.Length;
        report[5] = readLength;
        payload.CopyTo(report.AsSpan(6));
        return report;
    }

    private static byte[] Select(ushort register) => Frame(Transfer, [0, (byte)(register >> 8), (byte)register]);
    private static byte[] Value(byte value) => Frame(Transfer, [1, value]);
    private static byte[] Command() => Select(0x80E0);

    internal static byte[][] Read(Field field)
    {
        if (!Enum.IsDefined(field)) throw new ArgumentOutOfRangeException(nameof(field));
        return [Select((ushort)field), Frame(Transfer, [0x81], readLength: 1)];
    }

    internal static byte[][] Keyboard(ReadOnlySpan<AccentColor> zones, bool applyWithC2 = false)
    {
        if (zones.Length != 4) throw new ArgumentException("Expected four keyboard zones.", nameof(zones));
        Span<byte> block = stackalloc byte[14];
        block[0] = 3;
        block[1] = 12;
        int i = 2;
        foreach (var c in zones)
        {
            block[i++] = c.R;
            block[i++] = c.G;
            block[i++] = c.B;
        }
        // DA selects Static. C2 refreshes the current state and can restore a cached effect.
        return [Select(0x80F2), Frame(Transfer, block), Command(), Value(applyWithC2 ? (byte)0xC2 : (byte)0xDA)];
    }

    internal static byte[][] KeyboardBrightness(byte percent)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(percent, (byte)100);
        return [Select(0x80FE), Value(percent), Command(), Value(0xC2)];
    }

    /// <summary>Write the brightness register WITHOUT applying it. Measured on the AN18-61: the C2
    /// apply always restores the default Wave (active mode reads C5 even with 8490=DA), so a static
    /// paint or effect change that uses C2 visibly flashes the default effect first. The following
    /// DA (or animation) apply uses the newly written level itself.</summary>
    internal static byte[][] KeyboardBrightnessValue(byte percent)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(percent, (byte)100);
        return [Select(0x80FE), Value(percent)];
    }

    internal static byte[][] KeyboardPower(bool on) => [Command(), Value(on ? (byte)0xC1 : (byte)0xC0)];

    // Volatile resume mode. A command to 80E0 alone does not update 8490.
    // Leave timing and brightness alone: this is also the sequence used in the idle test.
    internal static byte[][] RememberAnimation(Animation animation)
    {
        if (!Enum.IsDefined(animation)) throw new ArgumentOutOfRangeException(nameof(animation));
        byte mode = (byte)animation;
        return [Select((ushort)Field.SavedMode), Value(mode), Command(), Value(mode)];
    }

    internal static byte[][] RememberStatic(ReadOnlySpan<AccentColor> zones)
        => [.. SaveStaticMode(), .. Keyboard(zones)];

    // The saved-mode write on its own. Static() sends this BEFORE KeyboardBrightness(level): the
    // brightness step applies C2, and C2 restores the mode read from 8490 — leaving it at the
    // previous effect (or the boot-time C5 wave) is what made every change pass visibly through
    // that effect before the new static colours landed.
    internal static byte[][] SaveStaticMode()
        => [Select((ushort)Field.SavedMode), Value(0xDA)];

    /// <summary>A static paint in one apply: saved mode, brightness register, colour block, then the
    /// explicit DA. No C2 — C2 always restores active C5 (the default Wave) even with 8490=DA, which
    /// made every brightness or colour change flash the default effect before DA landed.</summary>
    internal static byte[][] StaticPaint(byte level, ReadOnlySpan<AccentColor> zones)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(level, (byte)100);
        return [.. SaveStaticMode(), .. KeyboardBrightnessValue(level), .. Keyboard(zones)];
    }

    internal static byte[][] Animate(Animation animation, byte speed, Direction direction = Direction.Right,
        bool remember = false)
    {
        if (!Enum.IsDefined(animation)) throw new ArgumentOutOfRangeException(nameof(animation));
        CheckTiming(speed, direction);
        // With the latch set, the receiver overwrites 81FE from 848E during dispatch.
        // Both are shared with the bar. Do not change the latch itself.
        return [
            Select(0x848E), Value(speed), Select(0x81FE), Value(speed),
            Select(0x81FD), Value((byte)direction),
            .. (remember ? RememberAnimation(animation) : new[] { Command(), Value((byte)animation) })
        ];
    }

    internal static byte[][] Lightbar(BarMode mode, AccentColor color, byte brightness, byte speed,
        AccentColor secondary, byte secondaryLevel, Direction direction = Direction.Right)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(brightness, (byte)100);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(secondaryLevel, (byte)100);
        CheckTiming(speed, direction);
        // The second RGB triple and level are carried explicitly so callers can preserve them.
        var block = Frame(Transfer, [
            3, 13, color.R, color.G, color.B, secondary.R, secondary.G, secondary.B,
            brightness, secondaryLevel, 0, 0, 0, (byte)direction, speed
        ]);
        return mode == BarMode.Static
            ? [Select(0x81F2), block, Command(), Value((byte)mode)]
            : [Select(0x848E), Value(speed), Select(0x81F2), block, Command(), Value((byte)mode)];
    }

    private static void CheckTiming(byte speed, Direction direction)
    {
        if (speed is < 1 or > 9) throw new ArgumentOutOfRangeException(nameof(speed));
        if (!Enum.IsDefined(direction)) throw new ArgumentOutOfRangeException(nameof(direction));
    }

    internal static byte[][] ProfileColor(ProfileKind kind)
    {
        byte index = kind switch
        {
            ProfileKind.Eco => 1, ProfileKind.Quiet => 2, ProfileKind.Balanced => 3,
            ProfileKind.Performance => 4, ProfileKind.Turbo => 5,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        return [Select(0x80E6), Value(index)];
    }

    internal static byte[][] ProfileFlash(ProfileKind kind) =>
        [.. ProfileColor(kind), Command(), Value(0xCD)];

    /// <summary>Whether a Linux HID report descriptor exposes the COL04 collection this codec speaks to:
    /// application collection usage page 0xFF00 / usage 0x02 with report ID 0x0B and 2-byte feature,
    /// 41-byte input and 41-byte output payloads (plus the report ID on the wire). Linux has one hidraw node
    /// per physical HID device, so the node must be matched by its descriptor, not by a collection path.</summary>
    internal static bool MatchesDescriptor(ReadOnlySpan<byte> descriptor)
    {
        uint usagePage = 0, reportSize = 0, reportCount = 0, reportId = 0;
        uint localUsage = 0;
        bool hasLocalUsage = false;
        ulong featureBits = 0, inputBits = 0, outputBits = 0;
        var collections = new Stack<bool>();
        var globals = new Stack<(uint Page, uint Size, uint Count, uint Id)>();
        bool insideTarget = false, sawTarget = false;

        for (var i = 0; i < descriptor.Length;)
        {
            var prefix = descriptor[i++];
            if (prefix == 0xFE)
            {
                if (i + 1 >= descriptor.Length) return false;
                var longSize = descriptor[i];
                i += 2 + longSize;
                if (i > descriptor.Length) return false;
                continue;
            }

            var size = prefix & 3;
            if (size == 3) size = 4;
            var type = (prefix >> 2) & 3;
            var tag = (prefix >> 4) & 0xF;
            if (i + size > descriptor.Length) return false;
            uint data = 0;
            for (var j = 0; j < size; j++) data |= (uint)descriptor[i + j] << (8 * j);
            i += size;

            if (type == 1)
            {
                switch (tag)
                {
                    case 0x0: usagePage = data; break;
                    case 0x7: reportSize = data; break;
                    case 0x8: reportId = data; break;
                    case 0x9: reportCount = data; break;
                    case 0xA: globals.Push((usagePage, reportSize, reportCount, reportId)); break;
                    case 0xB:
                        if (globals.Count == 0) return false;
                        (usagePage, reportSize, reportCount, reportId) = globals.Pop();
                        break;
                }
            }
            else if (type == 2)
            {
                if (tag == 0x0) { localUsage = data; hasLocalUsage = true; }
            }
            else if (type == 0)
            {
                switch (tag)
                {
                    case 0xA:   // Collection
                        var target = data == 1 && usagePage == UsagePage && hasLocalUsage && localUsage == Usage;
                        var inherited = insideTarget;
                        collections.Push(inherited);
                        insideTarget = inherited || target;
                        if (target) sawTarget = true;
                        break;
                    case 0xC:   // End Collection
                        if (collections.Count == 0) return false;
                        insideTarget = collections.Pop();
                        break;
                    case 0x8:   // Input
                    case 0x9:   // Output
                    case 0xB:   // Feature
                        if (insideTarget && reportId == Id)
                        {
                            var bits = (ulong)reportSize * reportCount;
                            if (tag == 0x8) inputBits += bits;
                            else if (tag == 0x9) outputBits += bits;
                            else featureBits += bits;
                        }
                        break;
                }
                hasLocalUsage = false;
            }
        }

        return collections.Count == 0 && globals.Count == 0 && sawTarget && featureBits == 16 &&
               inputBits == (ReportLength - 1) * 8 && outputBits == (ReportLength - 1) * 8;
    }

    // No sequence number. A stale success can be identified by its lengths or echoed payload,
    // but open/close acknowledgements are identical. Never resend a write on an echo mismatch.
    internal static Reply Classify(ReadOnlySpan<byte> request, ReadOnlySpan<byte> reply)
    {
        if (request.Length != ReportLength || reply.Length != ReportLength ||
            request[0] != Id || request[2] != 0 || request[3] != Address ||
            reply[0] != Id || reply[1] != 0 || reply[3] != Address)
            return Reply.Invalid;

        int count = request[4];
        if (count > ReportLength - 6 || request[5] > 1 ||
            (request[5] == 1 && (count != 1 || request[6] != 0x81)) ||
            (request[1] == Transfer ? count == 0 : request[1] is not (0x13 or 0x15) || count != 0))
            return Reply.Invalid;
        if (reply[2] == 0x5A) return Reply.Rejected;
        if (reply[2] != 0x80 || reply[4] > ReportLength - 6 || reply[5] > ReportLength - 6)
            return Reply.Invalid;
        if (reply[4] != count || reply[5] != request[5]) return Reply.Unrelated;
        return request[5] == 1 || reply.Slice(6, count).SequenceEqual(request.Slice(6, count))
            ? Reply.Accepted : Reply.Unrelated;
    }
}
