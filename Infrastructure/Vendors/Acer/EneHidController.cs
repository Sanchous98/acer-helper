using AcerHelper.Domain;
using AcerHelper.Infrastructure.Lighting;

namespace AcerHelper.Infrastructure.Vendors.Acer;

// Windows RGB controller for the ENE HID device (VID 0x0CF2 / PID 0x5130, 11-byte feature report id 0xA4) —
// the same controller OpenRGB drives. Windows keeps this as the fallback for Acer configurations other than
// the Nitro AN18-61 with the COL04 firmware. On Linux the ENE transport was removed: those machines, and the
// AN18-61 in particular, drive lighting through the Acer EC's COL04 collection instead (see
// Col04Controller/Col04Session and docs/col04-lighting.md), because the ENE controller stops accepting
// keyboard writes when a device is attached to the first USB-C port. It exposes its physical regions as
// RgbZone bricks: "Keyboard" (multi sub-zone) and, on models that have it, "Lightbar". Keyboard brightness
// read-back isn't on this HID interface — it's the gaming WMI's job — so that reader is injected by
// AcerDevice. See docs/lighting-an18-61.md.
internal sealed partial class EneHidController : IRgbController
{
    private const int VID = 0x0CF2, PID = 0x5130, FeatureLen = 11;

    // ENE RGB packet: A4 [TGT] [MODE] [BRI 0..0x64] [SPD] [FLAG] c0 c1 c2 [ZONEMASK] 00
    // Colour byte ORDER is mode-dependent (verified on Nitro AN18-61): the arbitrary-colour writes — keyboard
    // STATIC and the lightbar (A4 65) — render the three bytes as R,G,B (a UI red must go out FF 00 00, else the
    // lightbar shows blue). The OPMODE profile-flash handler is a *separate* firmware path that instead
    // recognises its per-profile palette in B,G,R and whitelists it (see SetProfileFlash). Send() below emits the
    // R,G,B arbitrary-colour order; SetProfileFlash emits B,G,R itself and does not route through Send().
    // Zone masks: keyboard has 4 zones (0x0F = all); the lightbar has 5 (0x1F = all).
    // See docs/lighting-an18-61.md.
    private const byte ReportId = 0xA4, TgtKeyboard = 0x21, TgtLightbar = 0x65, OpMode = 0x06,
                       FlagStatic = 0x01, FlagEffect = 0x02, KbAllZones = 0x0F, LbAllZones = 0x1F, FullBright = 0x64;

    private readonly List<RgbZone> _zones = [];

    // Whether the ENE device answered the LAST time it was asked — a probe at construction, then whatever each
    // queued write reported (see WorkerLoop). THE ZONES DO NOT DEPEND ON IT. This controller used to return from
    // its constructor when OpenTransport() failed, which meant no zones, which meant no LightingViewModel, which
    // meant the Lighting page did not exist at all — the owner's report after the controller was left wedged by a
    // failed firmware handshake (PCI/Acpi Code 10, STATUS_DEVICE_POWER_FAILURE). One failed probe at startup must
    // not delete a section of the app for the whole session: the model says this machine HAS a lit keyboard, so
    // the section is built with its stored values, and this flag is the one thing that says the writes are not
    // landing. It also recovers, because the writer re-opens the transport on every write.
    private volatile bool _reachable;
    private readonly Action<byte>? _fallbackBrightness;

    public EneHidController(int keyboardZones, bool hasLightbar, Func<int?>? readKeyboardBrightness,
        Action<byte>? fallbackBrightness = null)
    {
        _fallbackBrightness = fallbackBrightness;
        _reachable = OpenTransport();   // a probe, NOT a gate — see _reachable

        // Feature writes go through a single background worker (see SetFeature), never the caller's (UI) thread:
        // WriteFeature is a synchronous no-timeout HID write, and on HID-over-I2C models (AN18-61) it can block
        // for a long time when that shared bus is saturated — e.g. an external USB-C display, worst at boot.
        // Doing it on the UI thread froze the whole app until the bus freed (monitor unplug); the worker keeps
        // such a stall off the UI thread. Always started: with no reachable controller it simply waits, and it is
        // the thread that performs the re-open that brings the lighting back without an app restart.
        _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "ene-hid-writer" };
        _worker.Start();

        _zones.Add(new RgbZone("Keyboard", keyboardZones,
            RgbEffects.Keyboard.Select(e => e.ToModeInfo()).ToList(),
            ApplyKeyboard, ApplyKeyboardZone, readKeyboardBrightness));

        if (hasLightbar)
            _zones.Add(new RgbZone("Lightbar", subZones: 1,
                RgbEffects.Lightbar.Select(e => e.ToModeInfo()).ToList(),
                ApplyLightbar, canFollowProfile: true));
    }

    public IReadOnlyList<RgbZone> Zones => _zones;

    // Acer-owned settings key for the lightbar's "follows performance profile" preference, surfaced through the
    // neutral IRgbController port so the app persists it generically (Settings stays vendor-agnostic). Only
    // present when this device actually has a lightbar (a CanFollowProfile zone).
    public string? ProfileFollowKey => _zones.Any(z => z.CanFollowProfile) ? "acer.lightbarFollowsProfile" : null;

    /// <summary>Whether the ENE answered last time it was asked (see <see cref="IRgbDevice.Reachable"/> and the
    /// ctor's note). Read by the lighting section on the UI thread, written by the writer thread and by the
    /// constructor — hence the volatile field.</summary>
    public bool Reachable => _reachable;

    private bool ApplyKeyboard(RgbModeInfo effect, byte brightness, byte speed, byte direction, AccentColor color)
    {
        var e = (RgbEffect)effect.Handle;
        return Send(TgtKeyboard, e.ModeByte, e.IsEffect, brightness, speed, Dir(e, direction), color, KbAllZones);
    }

    private bool ApplyKeyboardZone(int zoneIndex, byte brightness, AccentColor color)
        => Send(TgtKeyboard, RgbEffects.StaticModeByte, isEffect: false, brightness, speed: 0, FlagStatic, color, (byte)(1 << zoneIndex));

    // The performance-profile "operating mode" flash is a GLOBAL write (keyboard target 0x21, mode 0x06) that
    // paints BOTH the keyboard and the lightbar at once. Unlike the arbitrary-colour paths (which the firmware
    // renders R,G,B), the OPMODE handler recognises its per-profile palette in B,G,R and whitelists it — anything
    // else reverts to amber. So this path is NOT routed through Send() (that applies the R,G,B arbitrary order):
    // it emits the palette colour in B,G,R directly, reproducing byte-for-byte what NitroSense sends. This is how
    // the lightbar gets its per-profile colour when it "follows the profile" — it has no standalone software
    // colour, so we re-send this on each profile switch. See docs/lighting-an18-61.md.
    public bool SetProfileFlash(AccentColor color)
        => SetFeature([ReportId, TgtKeyboard, OpMode, 0x00, 0x00, FlagEffect, color.B, color.G, color.R, KbAllZones, 0x00]);

    /// <summary>THE FOLLOWS-PROFILE ZONE IS NOT WRITTEN AT ALL. The lightbar's per-profile colour reaches it
    /// through the ONE channel the firmware gives it: the global OPMODE flash (<see cref="SetProfileFlash"/>),
    /// which paints the keyboard and the lightbar together in the profile's palette colour. The arbitrary-colour
    /// path below (<c>A4 65</c>) is a DIFFERENT firmware path: it renders a slightly different shade of the same
    /// RGB, and it disturbs the EC's brightness state - which is exactly the pair of regressions the app shipped
    /// with when it started re-asserting the lightbar through it (0.39.4). A zone the firmware paints per profile
    /// is therefore left to the firmware, and the colour is re-asserted by re-sending the palette - once per
    /// action, at the action instant. See docs/lighting-an18-61.md.</summary>
    /// <remarks>There is deliberately no <c>A4 65</c> write here: the zone is addressed only by the operating-mode
    /// slot, and the lightbar's own custom colour (follows-profile OFF) goes through the panel's own apply op.</remarks>

    // Turn every zone off — blanks the backlight while it's hidden under a shut lid in clamshell (keep-awake)
    // mode; the app restores it by re-applying the current mode's lighting on lid-open. The keyboard honours the
    // brightness byte, so a STATIC write at brightness 0 darkens it; the lightbar ignores that byte (see
    // ApplyLightbar), so it's darkened with a black STATIC colour instead. A follows-profile lightbar (no panel)
    // is included too — its palette is repainted from the profile flash on the restore. Doesn't touch stored
    // state. See docs/lighting-an18-61.md.
    public bool Blank()
    {
        var off = new AccentColor(0, 0, 0);
        var ok = Send(TgtKeyboard, RgbEffects.StaticModeByte, isEffect: false, brightness: 0, speed: 0, FlagStatic, off, KbAllZones);
        if (_zones.Any(z => z.CanFollowProfile))   // model has a lightbar
            ok |= Send(TgtLightbar, RgbEffects.StaticModeByte, isEffect: false, FullBright, speed: 0, FlagStatic, off, LbAllZones);
        return ok;
    }

    private bool ApplyLightbar(RgbModeInfo effect, byte brightness, byte speed, byte direction, AccentColor color)
    {
        var e = (RgbEffect)effect.Handle;
        // The lightbar ignores the HID brightness byte, so emulate brightness by scaling the colour and send
        // full brightness (works for colour modes; self-cycling effects generate their own colours).
        return Send(TgtLightbar, e.ModeByte, e.IsEffect, FullBright, speed, Dir(e, direction), Scale(color, brightness), LbAllZones);
    }

    // Report byte[5] is the effect DIRECTION. For a directional effect (e.g. Wave) it's the user's choice
    // (1/2); otherwise it's the mode default the firmware expects — 0x02 for animated effects, 0x01 for static.
    /// <summary>The value for report byte[5]: a directional effect reports the user's 1/2 and anything else as
    /// STATIC (the firmware has no third direction), every other effect reports its mode default. Wrong is
    /// silent — a Wave that sweeps the other way, or an animated effect the firmware reads as static.
    ///
    /// Widened from <c>private</c> to <c>internal</c>, visibility only, so a test can pin the defaults without a
    /// hardware transport — the same precedent as <c>RyzenCurveOptimizer.Encode</c>/<c>CoreArg</c>/<c>GpuMargin</c>
    /// (see SmuOffsetEncodingTests.cs).</summary>
    internal static byte Dir(RgbEffect e, byte direction)
        => e.HasDirection ? (direction is 1 or 2 ? direction : FlagStatic)
                          : (e.IsEffect ? FlagEffect : FlagStatic);

    private bool Send(byte target, byte mode, bool isEffect, byte brightness, byte speed, byte direction, AccentColor c, byte zoneMask)
        => SetFeature([ReportId, target, mode, brightness, isEffect ? speed : (byte)0,
                       direction, c.R, c.G, c.B, zoneMask, 0x00]);   // arbitrary colours render R,G,B on the wire

    /// <summary>Brightness emulation for a surface whose firmware ignores the HID brightness byte (see
    /// ApplyLightbar): scale the colour by the requested percentage and send at full brightness. The clamp is
    /// the whole point — the parameter is a byte (0..255) but a percentage is 0..100, so without it a maximum
    /// request scales to 650 and WRAPS through the byte cast to 0x8A, i.e. the lightbar goes dim when asked for
    /// brightest. Integer division truncates, so the scaling is not exactly reversible.
    ///
    /// Widened from <c>private</c> to <c>internal</c>, visibility only, so a test can pin the arithmetic without
    /// a hardware transport — the same precedent as <c>RyzenCurveOptimizer.Encode</c>/<c>CoreArg</c>/<c>GpuMargin</c>
    /// (see SmuOffsetEncodingTests.cs).</summary>
    internal static AccentColor Scale(AccentColor c, byte brightness)
    {
        var b = Math.Clamp((int)brightness, 0, 100);
        return new AccentColor((byte)(c.R * b / 100), (byte)(c.G * b / 100), (byte)(c.B * b / 100));
    }

    // ---- serialized background writer ----
    // Every feature report is enqueued here and written by ONE long-lived worker thread — NOT the caller's
    // (UI) thread. WriteFeature (the per-OS transport) is a synchronous, no-timeout HID write that can block
    // hard on a contended HID-over-I2C bus; off the UI thread, that stall freezes only the worker, so the app
    // stays responsive. Fire-and-forget: SetFeature only enqueues. Writes coalesce by region (see SameRegion)
    // so a stalled worker can't accumulate — and won't replay — a flood of stale writes: when the bus frees it
    // applies just the latest state per region. A single in-flight write is also the de-facto circuit breaker,
    // keeping the app's bus contention minimal. See docs/lighting-an18-61.md.
    private readonly object _gate = new();
    private readonly List<byte[]> _pending = [];   // ordered; a superseded same-region write is moved to the TAIL
    private Thread? _worker;
    private bool _stopping;
    private const int MaxPending = 32;             // backstop only; coalescing keeps this to a handful

    // Inter-write pacing: a small gap between consecutive feature reports on the worker (NOT the UI thread —
    // this only ever stalls the writer). A full keyboard apply is several back-to-back reports; on a HID-over-I2C
    // bus that an externally-booted display is contending, a tight burst tends to land some reports corrupted
    // (amber fallback) and others clean ("half green/half orange"). Spacing the reports decorrelates them so they
    // don't all fall inside one contention window — it can't phase-lock to the display's traffic, only randomise
    // phase, so it *reduces* the odds of a fully corrupt apply rather than guaranteeing a clean one. 5 reports ×
    // this delay stays well under the ~120 ms apply debounce. 0 disables. See docs/lighting-an18-61.md.
    private const int PacingMs = 10;

    // Enqueue one report. Runs on the caller's thread (UI); never blocks, never touches hardware. Returns true
    // = accepted onto the queue (no lighting caller consumes the result — the old "hardware acknowledged"
    // meaning is gone).
    private bool SetFeature(byte[] report)
    {
        lock (_gate)
        {
            if (_stopping) return false;
            for (var i = 0; i < _pending.Count; i++)
                // Coalesce a superseded same-region write by MOVING it to the tail (not replacing in place): the
                // coordinator always enqueues the profile-flash (mode 0x06) BEFORE the keyboard paint (mode 0x02) so the
                // custom colour lands on top of the global flash. Move-to-tail orders each region by its most-recent enqueue,
                // so the latest paint stays AFTER the latest flash in every interleaving — including a multi-second bus stall
                // where a re-emitted flash+paint pair queues behind an in-flight write. In-place replacement would strand an
                // early paint ahead of a later flash and leave the keyboard showing the flash palette instead of the custom
                // colour. See docs/lighting-an18-61.md.
                if (SameRegion(_pending[i], report)) { _pending.RemoveAt(i); _pending.Add(report); Monitor.Pulse(_gate); return true; }
            if (_pending.Count >= MaxPending) _pending.RemoveAt(0);   // defensive FIFO evict; unreachable in practice
            _pending.Add(report);
            Monitor.Pulse(_gate);
        }
        return true;
    }

    // Same region = same target (byte 1), mode (byte 2) and zone mask (byte 9), so a brightness/colour drag
    // collapses to its latest value. The profile-flash (mode 0x06, which no keyboard effect uses) and each
    // keyboard sub-zone (distinct zone masks) are their own regions, so a flash never collapses a paint and
    // vice-versa; their relative order is handled by the move-to-tail coalescing in SetFeature.
    /// <summary>True when two reports describe the same REGION — same target (byte 1), mode (byte 2) and zone
    /// mask (byte 9) — so the queue can drop the superseded one. Deliberately blind to brightness/speed/
    /// direction/colour: those are the fields a drag or slider changes, and comparing them would let the queue
    /// grow with every frame of a drag instead of collapsing to the latest state. Getting the KEY wrong is the
    /// failure the comment above records — a flash the paint no longer sits on top of, leaving the keyboard on
    /// the profile palette instead of the chosen colour.
    ///
    /// Widened from <c>private</c> to <c>internal</c>, visibility only, so a test can pin the key without a
    /// hardware transport — the same precedent as <c>RyzenCurveOptimizer.Encode</c>/<c>CoreArg</c>/<c>GpuMargin</c>
    /// (see SmuOffsetEncodingTests.cs).</summary>
    internal static bool SameRegion(byte[] a, byte[] b)
        => a.Length > 9 && b.Length > 9 && a[1] == b[1] && a[2] == b[2] && a[9] == b[9];

    // The profile flash also targets the keyboard but its zero byte is NOT a brightness request.
    internal static byte? KeyboardBrightness(byte[] report) =>
        report[1] == TgtKeyboard && report[2] != OpMode ? report[3] : null;

    private void WorkerLoop()
    {
        while (true)
        {
            byte[] report;
            lock (_gate)
            {
                while (_pending.Count == 0 && !_stopping) Monitor.Wait(_gate);
                if (_pending.Count == 0) return;   // stopping and drained
                report = _pending[0];
                _pending.RemoveAt(0);
            }
            // WriteFeature drops the transport handle on failure so the next write re-opens (a bad boot-time
            // handle otherwise sticks forever); it swallows its own errors, the catch is belt-and-braces. The
            // RESULT is the controller's answer to "did the transport work just now" — the one thing the UI is
            // told, so a wedged device shows up as such instead of as a section that silently does nothing.
            try { _reachable = WriteFeature(report); } catch { _reachable = false; /* keep the worker alive */ }
            // WMI only covers brightness. Keep reporting HID unavailable for colours and the lightbar.
            if (!_reachable && _fallbackBrightness != null && KeyboardBrightness(report) is byte brightness)
            {
                try { _fallbackBrightness(brightness); }
                catch { /* a failed EC call must not stop HID recovery */ }
            }
            // Space the next report (see PacingMs). Outside _gate, so SetFeature can keep enqueuing meanwhile;
            // a trailing sleep with nothing queued only delays the worker's return to Wait — harmless.
            if (PacingMs > 0) Thread.Sleep(PacingMs);
        }
    }

    private void StopWorker()
    {
        Thread? t;
        lock (_gate) { _stopping = true; _pending.Clear(); Monitor.Pulse(_gate); t = _worker; }
        // Bounded: a worker stuck inside a blocked write is a background thread, so a timed-out Join can't keep
        // the process alive — we proceed and let CloseTransport unstick it (disposing the handle faults the write).
        t?.Join(TimeSpan.FromSeconds(1));
    }

    public void Dispose()
    {
        StopWorker();       // stop enqueuing/writing first ...
        CloseTransport();   // ... then release the handle (best-effort; also unsticks a blocked worker write)
    }

    // ---- transport, per-OS (found device? / send one feature report / release) ----
    private partial bool OpenTransport();
    private partial bool WriteFeature(byte[] report);
    private partial void CloseTransport();
}
