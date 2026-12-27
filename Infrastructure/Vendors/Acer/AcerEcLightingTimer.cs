namespace AcerHelper.Infrastructure.Vendors.Acer;

/// <summary>Offline COL01 timer frames for AN18-61. This operation also writes
/// brightness. Preserve the level from a fresh, recognised settings reply.
/// See docs/col04-lighting.md; no hardware calls here.</summary>
internal static class AcerEcLightingTimer
{
    private const ushort Feature = 0x000A;
    private const byte Keyboard = 2;

    internal static byte[] Query() => AcerEcHidController.FrameFor(Feature, 2, Keyboard);

    internal static byte[]? Reapply(ReadOnlySpan<byte> settings) => Build(settings, null);

    internal static byte[]? WithTimeout(ReadOnlySpan<byte> settings, byte seconds)
    {
        if (!TestedDuration(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
        return Build(settings, seconds);
    }

    private static bool TestedDuration(byte seconds) => seconds is 10 or 20 or 30;

    private static byte[]? Build(ReadOnlySpan<byte> settings, byte? seconds)
    {
        // A stale power-source reply, an apply acknowledgement or an unknown
        // layout must not turn into a new keyboard policy.
        ReadOnlySpan<byte> prefix = [0xA0, 0, 0xE0, 0x0A, 0, 0, Keyboard];
        if (settings.Length != 65 || !settings.StartsWith(prefix) ||
            settings[7] > 1 || settings[8] != 0 || settings[10] != 0 ||
            !TestedDuration(settings[11]) || settings[12] != 0 ||
            settings[9] is not (25 or 50 or 75 or 100))
            return null;

        var frame = AcerEcHidController.FrameFor(Feature, 1, Keyboard);
        frame[7] = 1;
        frame[9] = settings[9];
        frame[11] = seconds ?? settings[11];
        return frame;
    }
}
