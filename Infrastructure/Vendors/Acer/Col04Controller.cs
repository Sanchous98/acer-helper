using AcerHelper.Domain;
using AcerHelper.Infrastructure.Lighting;
using static AcerHelper.Infrastructure.Vendors.Acer.AcerCol04Lighting;
using Paint = AcerHelper.Infrastructure.Vendors.Acer.Col04Paint;
using Target = AcerHelper.Infrastructure.Vendors.Acer.Col04Target;

namespace AcerHelper.Infrastructure.Vendors.Acer;

internal sealed class Col04Controller : IRgbController
{
    private readonly object _gate = new();
    private readonly List<Paint> _pending = [];
    private readonly AccentColor[] _colors = new AccentColor[4];
    private int _knownZones;
    private readonly Thread _worker;
    private readonly Col04Session _session = new();
    private readonly Func<byte[][], byte?, byte?> _send;
    private readonly Col04PaintStrategy _strategy;
    private bool _stop;
    private volatile bool _reachable;
    private Direction _direction = Direction.Right;
    private byte _speed = 5;
    public bool Reachable => _reachable;
    public string ProfileFollowKey => "acer.lightbarFollowsProfile";
    public IReadOnlyList<RgbZone> Zones { get; }

    internal Col04Controller(AcerEcHidController ec, Col04PaintStrategy strategy,
        Func<int?>? readLevel = null, Action<byte>? prepareLevel = null)
        : this(readLevel, (session, reports, level) =>
        {
            byte? result = null;
            ec.LightingTransaction(() =>
            {
                session.Send(reports, () => { if (level is byte brightness) prepareLevel?.Invoke(brightness); });
                result = session.LastRead;
            });
            return result;
        }, Probe(), strategy)
    {
    }

    private static bool Probe()
    {
        try { return Col04Session.Find() != null; }
        catch { return false; }
    }

    internal Col04Controller(Func<int?>? readLevel, Func<Col04Session, byte[][], byte?, byte?> send, bool reachable,
        Col04PaintStrategy strategy)
    {
        _reachable = reachable;
        _send = (reports, level) => send(_session, reports, level);
        _strategy = strategy;
        Zones = [
            new("Keyboard", 4, RgbEffects.Keyboard.Select(e => e.ToModeInfo()).ToList(),
                Keys, Zone, readLevel, applyColors: Colors),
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
            var animation = AnimationFor(effect.ModeByte);
            return Queue(new(Target.Keys, _strategy.Effect(level, animation, _speed, _direction), level));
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

    private bool Colors(byte level, AccentColor[] colors)
    {
        lock (_gate)
        {
            colors.CopyTo(_colors, 0);
            _knownZones = 15;
            return Static(level);
        }
    }

    private bool Static(byte level) => Queue(new(Target.Keys, _strategy.Static(level, _colors), level));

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

    public void PrepareProfileColor(AccentColor color)
    {
        if (!_strategy.StagePalette || AcerProfiles.KindForFlash(color) is not { } kind) return;
        lock (_gate)
        {
            if (_stop || !_reachable) return;
            _pending.Clear();
            Queue(new(Target.Palette, ProfileColor(kind)));
        }
    }

    public bool SetProfileFlash(AccentColor color)
    {
        lock (_gate)
        {
            if (AcerProfiles.KindForFlash(color) is not { } kind) return false;
            // Paint() follows the flash with the destination profile's zones.
            // Never send a queued repaint of the outgoing profile ahead of it.
            if (_strategy.StagePalette) _pending.Clear();
            return Queue(new(Target.Flash, ProfileFlash(kind)));
        }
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

    private bool Superseded(Paint paint)
    {
        lock (_gate) return _stop || _pending.Any(p => p.Target is Target.Flash or Target.Palette ||
            (p.Target == Target.Keys && !paint.Matches(p)));
    }

    private void Work()
    {
        bool logged = false;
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
                _strategy.Apply(paint, _send, () => Superseded(paint));
                _reachable = true;
                logged = false;
            }
            catch (Exception ex)
            {
                _strategy.Invalidate();
                _reachable = false;
                System.Diagnostics.Trace.WriteLine(ex);
                if (!logged || _session.Faulted)
                {
                    try
                    {
                        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AcerHelper");
                        Directory.CreateDirectory(folder);
                        File.WriteAllText(Path.Combine(folder, "col04-last-error.log"),
                            $"{DateTimeOffset.Now:O} target={paint.Target} cleanupFailed={_session.Faulted}\n{ex}");
                        logged = true;
                    }
                    catch { /* Diagnostics must not interfere with session handling. */ }
                }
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
