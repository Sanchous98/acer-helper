namespace AcerHelper.Domain;

// The model half of a small OpenRGB-style RGB framework. A device's lighting is assembled from bricks, and
// these are the two the application reasons about:
//   RgbZone    — a controllable region (its effect list + apply ops), optionally split into sub-zones.
//   IRgbDevice — the device's RGB surface, built by concatenating the zones its transports produce.
// The UI binds to IRgbDevice.Zones and renders one panel per zone, so it adapts to whatever the active
// controllers advertise — no keyboard/lightbar assumptions baked into the port.
// The transport half of the framework — IRgbController, the brick that DRIVES hardware, and RgbDevice, which
// concatenates controllers' zones and owns them — is Infrastructure/Lighting/RgbController.cs: assembling
// transports and releasing their handles is integration, and the domain names neither of them.

/// <summary>One controllable lighting region: an effect list plus apply operations. A zone may be split
/// into <see cref="SubZones"/> individually-addressable regions (e.g. a 4-zone keyboard); when it can't,
/// <see cref="SubZones"/> is 1 and <see cref="ApplySubZone"/> is a no-op. Apply is live (no confirm).
///
/// <see cref="SubZones"/> IS AT LEAST 1 BY CONSTRUCTION, which is the sentence above expressed as a rule rather
/// than as prose. It used to be a primary-constructor parameter held verbatim, so a zone could exist with 0
/// sub-zones — a count of addressable regions that names none — and every consumer compensated: the one that
/// reads it asks <c>applySubZone != null &amp;&amp; subZones &gt; 1</c> (<see cref="HasSubZones"/>), which happens
/// to give 0 the same answer as 1. A caller that said 0 was therefore understood as "this zone cannot be split",
/// which is what the type's own doc says that state MEANS, so the reader's floor of 1 is stated here instead of
/// being left to each consumer to reproduce. (It is reachable rather than theoretical: the number comes from the
/// user-editable model descriptor, Infrastructure/Vendors/Acer/AcerModel.cs <c>Zones</c>, so a hand-edited
/// override could carry 0 — and refusing it would crash composition over a keyboard layout, while correcting it
/// gives exactly the zone the doc describes.)
///
/// A normal constructor rather than a primary one, because the correction has to happen on the way in and a
/// primary constructor's parameters are captured verbatim. Note what this does NOT close: the correction is a
/// clamp, so a caller handing over 0 gets a zone, not an error. That is deliberate — the value has one legal
/// reading and the type applies it.</summary>
public sealed class RgbZone
{
    public RgbZone(
        string name,
        int subZones,
        IReadOnlyList<RgbModeInfo> effects,
        Func<RgbModeInfo, byte, byte, byte, AccentColor, bool> applyEffect,   // (effect, brightness, speed, direction, colour)
        Func<int, byte, AccentColor, bool>? applySubZone = null,
        Func<int?>? readBrightness = null,
        bool canFollowProfile = false,
        Func<byte, AccentColor[], bool>? applyColors = null)
    {
        Name = name;
        SubZones = Math.Max(1, subZones);
        Effects = effects;
        _applyEffect = applyEffect;
        _applySubZone = applySubZone;
        _applyColors = applyColors;
        _readBrightness = readBrightness;
        CanFollowProfile = canFollowProfile;
    }

    private readonly Func<RgbModeInfo, byte, byte, byte, AccentColor, bool> _applyEffect;
    private readonly Func<int, byte, AccentColor, bool>? _applySubZone;
    private readonly Func<byte, AccentColor[], bool>? _applyColors;
    private readonly Func<int?>? _readBrightness;

    public string Name { get; }

    /// <summary>How many individually-addressable regions this zone is split into — never fewer than 1, because
    /// a region count of 0 describes no zone at all. See the type's note.</summary>
    public int SubZones { get; }

    public IReadOnlyList<RgbModeInfo> Effects { get; }

    /// <summary>True for a zone the firmware already paints per performance-profile (the Acer lightbar). Such a
    /// zone can be left entirely to the firmware — showing its per-profile palette colour seamlessly — instead
    /// of being user-driven; the app exposes a single "follows performance profile" switch for these zones and,
    /// while it's on, does not build a panel for them or send them anything.</summary>
    public bool CanFollowProfile { get; }

    /// <summary>True when the zone exposes per-sub-zone colours (multi-zone + a sub-zone applier). The
    /// <c>&gt; 1</c> is the question "is this zone SPLIT", not a guard against a bad count: <see cref="SubZones"/>
    /// cannot be below 1, and a zone of exactly one region has nothing to address individually.</summary>
    public bool HasSubZones => _applySubZone != null && SubZones > 1;

    public bool ApplyEffect(RgbModeInfo effect, byte brightness, byte speed, byte direction, AccentColor color)
        => _applyEffect(effect, brightness, speed, direction, color);

    public bool ApplySubZone(int index, byte brightness, AccentColor color)
        => _applySubZone?.Invoke(index, brightness, color) ?? false;

    public bool ApplyColors(byte brightness, AccentColor[] colors)
    {
        if (colors.Length != SubZones) throw new ArgumentException("Expected one colour per subzone.", nameof(colors));
        if (_applyColors != null) return _applyColors(brightness, colors);
        bool ok = true;
        for (int i = 0; i < colors.Length; i++) ok &= ApplySubZone(i, brightness, colors[i]);
        return ok;
    }

    /// <summary>The zone's brightness the firmware currently reports (0..100), or null if it can't be read.
    /// The RGB itself is usually a write-only transport, but some zones expose a brightness read (e.g. the
    /// Acer keyboard via the gaming WMI) so the UI can sync to out-of-band Fn-key changes.</summary>
    public int? ReadBrightness() => _readBrightness?.Invoke();
}

/// <summary>A device's RGB surface: a set of independently-controllable <see cref="RgbZone"/>s. This is the
/// capability port — a machine whose <c>Lighting</c> slot is <c>null</c> has no RGB; an empty zone list means
/// the transport was present but exposed nothing.</summary>
public interface IRgbDevice
{
    IReadOnlyList<RgbZone> Zones { get; }

    /// <summary>Paint the device's "operating mode" indicator (a global flash across the lit surfaces) with a
    /// colour, if any controller supports it. Used to reproduce the per-performance-profile lightbar colour on
    /// a profile switch (the firmware only accepts its per-profile palette here). Returns false if unsupported.
    ///
    /// IT IS ALSO THE ONLY CHANNEL a follows-profile zone has. A zone the firmware paints per profile (the Acer
    /// lightbar) is left ENTIRELY to the firmware: the app sends it nothing, because a zone write is a different
    /// firmware path than the operating-mode slot and does not render the same colour (a zone write shows a
    /// slightly different shade, and it disturbs the EC's brightness state). The zone's colour is therefore
    /// re-asserted by re-sending this palette - once per action, at the action instant - and never by writing
    /// the zone. See <see cref="RgbZone.CanFollowProfile"/> and docs/lighting-an18-61.md.</summary>
    bool SetProfileFlash(AccentColor color);

    /// <summary>Turn every controllable zone off (brightness 0). Used to blank a backlight that's hidden — e.g.
    /// the lid is shut but the machine stays awake in clamshell (keep-awake) mode — without disturbing the app's
    /// stored per-zone state; restore by re-applying the current mode's lighting. Returns false if no controller
    /// supports it.</summary>
    bool Blank();

    /// <summary>The settings key under which the "follows performance profile" preference for a profile-indicator
    /// zone is stored, or null if the device has none. The key string is owned by the backend (opaque here), so
    /// the flag stays vendor-scoped while the app plumbing (LaptopService.GetDeviceFlag) stays generic.</summary>
    string? ProfileFollowKey { get; }

    /// <summary>Whether the transport LAST ANSWERED — i.e. whether the zones above can be driven right now.
    /// THE ZONES AND THIS ANSWER ARE INDEPENDENT, and that separation is the point: a model that HAS a lit
    /// keyboard still has one when its controller is wedged (the Acer ENE sitting in Code 10 after a failed
    /// firmware handshake), so the section is still built, still shows the user's stored values, and says the
    /// controller is not answering instead of vanishing from the app.
    ///
    /// It is the last KNOWN answer, not a live probe: a controller learns it failed when a write fails and
    /// learned it works when a write lands, so the value is corrected by USE. True by default, which is the
    /// honest answer for a port that does not track it — and the reason a fake in a test needs to say nothing.
    /// See <c>EneHidController.Reachable</c> and docs/lighting-an18-61.md.</summary>
    bool Reachable => true;
}
