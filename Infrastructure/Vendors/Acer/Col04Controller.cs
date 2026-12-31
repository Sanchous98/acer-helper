using AcerHelper.Domain;
using AcerHelper.Infrastructure.Lighting;
using static AcerHelper.Infrastructure.Vendors.Acer.AcerCol04Lighting;

namespace AcerHelper.Infrastructure.Vendors.Acer;

internal sealed class Col04Controller : IRgbController
{
    private enum Target { Palette, Flash, Keys, Bar }
    private sealed record Paint(Target Target, byte[][] Reports, byte? Level = null,
        TaskCompletionSource? Completion = null);
    private readonly object _gate = new();
    private readonly List<Paint> _pending = [];
    private readonly AccentColor[] _colors = new AccentColor[4];
    private int _knownZones;
    private readonly Thread _worker;
    private readonly Col04Session _session = new();
    private readonly Func<byte[][], byte?, byte?> _send;
    private readonly Col04PaintPolicy _policy;
    private readonly Func<long> _clock;
    private bool _stop;
    private volatile bool _reachable;
    private Direction _direction = Direction.Right;
    private byte _speed = 5;
    public bool Reachable => _reachable;
    public string ProfileFollowKey => "acer.lightbarFollowsProfile";
    public IReadOnlyList<RgbZone> Zones { get; }

    internal Col04Controller(AcerEcHidController ec, Col04PaintPolicy policy,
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
        }, Probe(), policy)
    {
    }

    private static bool Probe()
    {
        try { return Col04Session.Find() != null; }
        catch { return false; }
    }

    internal Col04Controller(Func<int?>? readLevel, Func<Col04Session, byte[][], byte?, byte?> send, bool reachable,
        Col04PaintPolicy policy, Func<long>? clock = null)
    {
        _reachable = reachable;
        _send = (reports, level) => send(_session, reports, level);
        _policy = policy;
        _clock = clock ?? (() => Environment.TickCount64);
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
            var frames = Animate(AnimationFor(effect.ModeByte), _speed, _direction, remember: true);
            if (!_policy.CheckIdleLevel) frames = [.. KeyboardBrightnessValue(level), .. frames];
            return Queue(new(Target.Keys, frames, level));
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
        Queue(new(Target.Keys, _policy.CheckIdleLevel ? RememberStatic(_colors) : StaticPaint(level, _colors), level));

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
        if (!_policy.StagePalette || AcerProfiles.KindForFlash(color) is not { } kind) return;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_stop || !_reachable) return;
            _pending.Clear();
            Queue(new(Target.Palette, ProfileColor(kind), Completion: ready));
        }
        // Only the worker touches HID. Never let a blocked device hold up
        // power policy indefinitely; the normal post-switch flash is retained.
        if (!ready.Task.Wait(180))
        {
            lock (_gate) _pending.RemoveAll(p => p.Completion == ready);
        }
    }

    public bool SetProfileFlash(AccentColor color)
    {
        lock (_gate)
        {
            if (AcerProfiles.KindForFlash(color) is not { } kind) return false;
            // Paint() follows the flash with the destination profile's zones.
            // Never send a queued repaint of the outgoing profile ahead of it.
            if (_policy.StagePalette) _pending.Clear();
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

    private static bool Same(Paint paint, Paint? prior) => prior != null && paint.Level == prior.Level &&
        paint.Reports.Length == prior.Reports.Length &&
        paint.Reports.Zip(prior.Reports).All(pair => pair.First.SequenceEqual(pair.Second));

    private void Work()
    {
        Paint? lastKeys = null;
        Paint? lastBar = null;
        long lastChange = 0, lastBarChange = 0, lastRearm = 0;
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
                // The ENE coordinator sends eight identical replays over 3.2s.
                // COL04 acknowledges each transfer. Replaying C2 restores a stale
                // effect and restarting an animation at 400ms intervals is visible.
                var now = _clock();
                if (!_policy.CheckIdleLevel)
                {
                    // Keep the Bazzite sequence and its bounded repaint burst.
                    _send(paint.Reports, paint.Level);
                }
                else if (paint.Target == Target.Keys && paint.Level is byte level)
                {
                    if (now - lastChange < 4000 && Same(paint, lastKeys)) continue;
                    bool restore = level == 0 || lastKeys?.Level != level;
                    if (!restore)
                    {
                        // Display the new effect first. After a possible idle
                        // timeout check the actual receiver level in this session.
                        if (now - lastRearm < 4000) _send(paint.Reports, null);
                        else
                        {
                            var actual = _send([.. paint.Reports, .. Read(Field.Brightness)], null);
                            // A newer profile or edit can arrive during this session.
                            // Don't spend another session waking the outgoing mode.
                            lock (_gate)
                            {
                                if (_stop) return;
                                if (_pending.Any(p => p.Target is Target.Flash or Target.Palette ||
                                    (p.Target == Target.Keys && !Same(paint, p))))
                                {
                                    lastChange = lastRearm = _clock() - 4000;
                                    continue;
                                }
                            }
                            restore = actual != level;
                            // COL01 can reset the active effect to Wave. Never
                            // send it after the selected mode. Only a wake or
                            // level change needs the full preparation sequence.
                        }
                    }
                    if (restore)
                    {
                        _send([.. KeyboardBrightness(level), .. paint.Reports], level);
                        lastRearm = _clock();
                    }
                    lastKeys = paint;
                    lastChange = _clock();
                }
                else if (paint.Target == Target.Bar)
                {
                    if (now - lastBarChange < 4000 && Same(paint, lastBar)) continue;
                    _send(paint.Reports, null);
                    lastBar = paint;
                    lastBarChange = _clock();
                }
                else
                {
                    _send(paint.Reports, null);
                    lastBar = null;
                    if (paint.Target is Target.Flash or Target.Palette)
                    {
                        // Retain only the previous level as a hint. Always send
                        // the destination mode and check the post-flash level.
                        lastChange = lastRearm = _clock() - 4000;
                    }
                    else lastKeys = null; // lid blank
                }
                _reachable = true;
                logged = false;
            }
            catch (Exception ex)
            {
                lastKeys = lastBar = null;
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
            finally { paint.Completion?.TrySetResult(); }
        }
    }

    public void Dispose()
    {
        lock (_gate) { _stop = true; _pending.Clear(); Monitor.Pulse(_gate); }
        _worker.Join(TimeSpan.FromSeconds(5));
    }
}
