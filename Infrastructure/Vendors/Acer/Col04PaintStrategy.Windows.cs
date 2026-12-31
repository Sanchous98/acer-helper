using AcerHelper.Domain;
using static AcerHelper.Infrastructure.Vendors.Acer.AcerCol04Lighting;

namespace AcerHelper.Infrastructure.Vendors.Acer;

internal sealed class WindowsCol04PaintStrategy(Func<long>? clock = null) : Col04PaintStrategy
{
    private const int BurstMs = 4000;
    private readonly Func<long> _clock = clock ?? (() => Environment.TickCount64);
    private Col04Paint? _keys, _bar;
    private long _keyTime, _barTime, _wakeTime;

    internal override bool StagePalette => true;
    internal override byte[][] Static(byte level, AccentColor[] colors) => RememberStatic(colors);
    internal override byte[][] Effect(byte level, Animation mode, byte speed, Direction direction) =>
        Animate(mode, speed, direction, remember: true);
    internal override void Invalidate() => _keys = _bar = null;

    internal override void Apply(Col04Paint paint, Func<byte[][], byte?, byte?> send, Func<bool> superseded)
    {
        var now = _clock();
        if (paint.Target == Col04Target.Bar)
        {
            if (now - _barTime < BurstMs && paint.Matches(_bar)) return;
            send(paint.Reports, null);
            _bar = paint;
            _barTime = _clock();
            return;
        }
        if (paint.Target != Col04Target.Keys || paint.Level is not byte level)
        {
            send(paint.Reports, null);
            _bar = null;
            if (paint.Target == Col04Target.Keys) _keys = null; // lid blank
            _keyTime = _wakeTime = _clock() - BurstMs;
            return;
        }

        if (now - _keyTime < BurstMs && paint.Matches(_keys)) return;
        bool restore = level == 0 || _keys?.Level != level;
        if (!restore)
        {
            if (now - _wakeTime < BurstMs) send(paint.Reports, null);
            else
            {
                var actual = send([.. paint.Reports, .. Read(Field.Brightness)], null);
                if (superseded())
                {
                    _keyTime = _wakeTime = _clock() - BurstMs;
                    return;
                }
                restore = actual != level;
            }
        }
        if (restore)
        {
            send([.. KeyboardBrightness(level), .. paint.Reports], level);
            _wakeTime = _clock();
        }
        _keys = paint;
        _keyTime = _clock();
    }
}
