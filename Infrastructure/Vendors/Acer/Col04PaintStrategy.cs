using AcerHelper.Domain;
using static AcerHelper.Infrastructure.Vendors.Acer.AcerCol04Lighting;

namespace AcerHelper.Infrastructure.Vendors.Acer;

internal enum Col04Target { Palette, Flash, Keys, Bar }

internal sealed record Col04Paint(Col04Target Target, byte[][] Reports, byte? Level = null)
{
    internal bool Matches(Col04Paint? other) => other != null && Target == other.Target &&
        Level == other.Level && Reports.Length == other.Reports.Length &&
        Reports.Zip(other.Reports).All(pair => pair.First.SequenceEqual(pair.Second));
}

// Each controller owns a strategy. Only the worker runs Apply and Invalidate;
// frame construction on the caller's thread is pure.
internal abstract class Col04PaintStrategy
{
    internal virtual bool StagePalette => false;
    internal abstract byte[][] Static(byte level, AccentColor[] colors);
    internal abstract byte[][] Effect(byte level, Animation mode, byte speed, Direction direction);
    internal abstract void Apply(Col04Paint paint, Func<byte[][], byte?, byte?> send, Func<bool> superseded);
    internal virtual void Invalidate() { }
}

// Direct mode is portable and is exercised by the transport-free tests on both builds.
internal sealed class DirectCol04PaintStrategy : Col04PaintStrategy
{
    internal override byte[][] Static(byte level, AccentColor[] colors) => StaticPaint(level, colors);
    internal override byte[][] Effect(byte level, Animation mode, byte speed, Direction direction) =>
        [.. KeyboardBrightnessValue(level), .. Animate(mode, speed, direction, remember: true)];
    internal override void Apply(Col04Paint paint, Func<byte[][], byte?, byte?> send, Func<bool> superseded)
        => send(paint.Reports, paint.Level);
}
