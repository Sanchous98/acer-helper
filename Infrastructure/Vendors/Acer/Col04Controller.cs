using AcerHelper.Domain;
using AcerHelper.Infrastructure.Lighting;
using static AcerHelper.Infrastructure.Vendors.Acer.AcerCol04Lighting;

namespace AcerHelper.Infrastructure.Vendors.Acer;

internal sealed class Col04Controller : IRgbController
{
    private enum Target { Flash, Keys, Bar }
    private sealed record Paint(Target Target, byte[][] Reports, byte? Level = null);
    private readonly object _gate = new();
    private readonly List<Paint> _pending = [];
    private readonly AccentColor[] _colors = new AccentColor[4];
    private int _knownZones;
    private readonly Thread _worker;
    private readonly Col04Session _session = new();
    private readonly Action<byte[][], byte?> _send;
    private bool _stop;
    private volatile bool _reachable;
    private Direction _direction = Direction.Right;
    private byte _speed = 5;
    public bool Reachable => _reachable;
    public string ProfileFollowKey => "acer.lightbarFollowsProfile";
    public IReadOnlyList<RgbZone> Zones { get; }

    internal Col04Controller(AcerEcHidController ec, Func<int?>? readLevel, Action<byte>? setLevel,
        bool rearmTimer = true)
        : this(readLevel, (session, reports, level) =>
            ec.LightingTransaction(() => session.Send(reports, () =>
            {
                if (level is not byte brightness) return;
                setLevel?.Invoke(brightness);
                // Rearming through COL01 writes the lighting settings frame; measured on the AN18-61
                // that write resets the receiver's active mode to C5 (the default Wave) before the
                // COL04 frames land. Linux passes rearmTimer:false to avoid that flash.
                if (!rearmTimer) return;
                // Disabled timers and non-table brightness levels cannot be
                // replayed safely. They must not block a colour change.
                if (brightness != 0 && !ec.SetLightingTimer())
                    System.Diagnostics.Trace.WriteLine("COL01 timer rearm skipped or unconfirmed.");
            })), Probe())
    {
    }

    private static bool Probe()
    {
        try { return Col04Session.Find() != null; }
        catch { return false; }
    }

    internal Col04Controller(Func<int?>? readLevel, Action<Col04Session, byte[][], byte?> send, bool reachable)
    {
        _reachable = reachable;
        _send = (reports, level) => send(_session, reports, level);
        Zones = [
            new("Keyboard", 4, RgbEffects.Keyboard.Select(e => e.ToModeInfo()).ToList(),
                Keys, Zone, readLevel),
            new("Lightbar", 1, RgbEffects.Lightbar.Select(e =>
                e.ModeByte == 4 ? new RgbModeInfo(e.Name, true, true, e) : e.ToModeInfo()).ToList(),
                Bar, canFollowProfile: true)
        ];
        _worker = new Thread(Work) { IsBackground = true, Name = "acer-col04" };
        _worker.Start();
    }

    internal static Animation AnimationFor(byte mode) => mode switch
    {
        4 => Animation.Breathing, 5 => Animation.Neon, 7 => Animation.Wave,
        8 => Animation.Shifting, 9 => Animation.Zoom, 10 => Animation.Meteor,
        11 => Animation.Twinkling, _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    private bool Keys(RgbModeInfo mode, byte level, byte speed, byte direction, AccentColor color)
    {
        lock (_gate)
        {
            var effect = (RgbEffect)mode.Handle;
            if (!effect.IsEffect)
            {
                Array.Fill(_colors, color);
                _knownZones = 15;
                return Static(level);
            }
            _speed = Math.Clamp(speed, (byte)1, (byte)9);
            _direction = direction == 2 ? Direction.Left : Direction.Right;
            return Queue(new(Target.Keys, [.. KeyboardBrightnessValue(level),
                .. Animate(AnimationFor(effect.ModeByte), _speed, _direction, remember: true)], level));
        }
    }

    private bool Zone(int index, byte level, AccentColor color)
    {
        lock (_gate)
        {
            if ((uint)index >= 4) return false;
            _colors[index] = color;
            // The panel supplies all four slots in order. Never send a block
            // containing default black for slots we have not seen yet.
            _knownZones |= 1 << index;
            if (_knownZones != 15) return !_stop;
            return Static(level);
        }
    }

    private bool Static(byte level) =>
        Queue(new(Target.Keys, StaticPaint(level, _colors), level));

    private bool Bar(RgbModeInfo mode, byte level, byte speed, byte direction, AccentColor color)
    {
        lock (_gate)
        {
            var kind = ((RgbEffect)mode.Handle).ModeByte switch
            {
                4 => BarMode.Breathing, 5 => BarMode.Neon, _ => BarMode.Static
            };
            if (kind != BarMode.Static) _speed = Math.Clamp(speed, (byte)1, (byte)9);
            return Queue(new(Target.Bar, Lightbar(kind, color, level, _speed, new(0, 255, 0), 100, _direction)));
        }
    }

    public bool SetProfileFlash(AccentColor color)
    {
        lock (_gate)
            return AcerProfiles.KindForFlash(color) is { } kind && Queue(new(Target.Flash, ProfileFlash(kind)));
    }

    public bool Blank()
    {
        lock (_gate)
        {
            _pending.Clear();
            return Queue(new(Target.Keys, KeyboardBrightness(0))) &&
                Queue(new(Target.Bar, Lightbar(BarMode.Static, new(0, 0, 0), 0, _speed, new(0, 255, 0), 100, _direction)));
        }
    }

    // Called under _gate. Replace whole operations, never individual register writes.
    private bool Queue(Paint paint)
    {
        if (_stop) return false;
        _pending.RemoveAll(p => p.Target == paint.Target);
        _pending.Add(paint);
        Monitor.Pulse(_gate);
        return true;
    }

    private void Work()
    {
        Paint? lastKeys = null;
        long lastChange = 0;
        while (true)
        {
            Paint paint;
            lock (_gate)
            {
                while (!_stop && _pending.Count == 0) Monitor.Wait(_gate);
                if (_stop) return;
                paint = _pending[0];
                _pending.RemoveAt(0);
            }
            try
            {
                // The coordinator repeats the same paint for ~3.2s after switching.
                // Do not restart the idle countdown on every repeat.
                bool repeat = paint.Target == Target.Keys && lastKeys != null &&
                    Environment.TickCount64 - lastChange < 4000 &&
                    paint.Reports.Length == lastKeys.Reports.Length &&
                    paint.Reports.Zip(lastKeys.Reports).All(pair => pair.First.SequenceEqual(pair.Second));
                _send(paint.Reports, repeat ? null : paint.Level);
                if (paint.Target == Target.Flash) lastKeys = null;
                if (paint.Target == Target.Keys && !repeat)
                {
                    lastKeys = paint;
                    lastChange = Environment.TickCount64;
                }
                _reachable = true;
            }
            catch (Exception ex)
            {
                _reachable = false;
                System.Diagnostics.Trace.WriteLine(ex);
                if (!_session.Faulted) continue;
                lock (_gate) { _stop = true; _pending.Clear(); }
                return;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate) { _stop = true; _pending.Clear(); Monitor.Pulse(_gate); }
        _worker.Join(TimeSpan.FromSeconds(5));
    }
}
