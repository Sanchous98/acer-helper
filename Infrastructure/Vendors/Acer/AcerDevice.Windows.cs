using AcerHelper.Application;
using AcerHelper.Domain;
using AcerHelper.Infrastructure.Lighting;
using AcerHelper.Infrastructure.Vendors.Generic;

namespace AcerHelper.Infrastructure.Vendors.Acer;

// Windows: create the Acer transports (WMI) and wire the generic feature holders (DelegatePorts.cs) to the
// per-feature encoding methods below. All the Acer-on-Windows encoding lives here (indices, bit-packing,
// magic values) as named methods + a few WMI call helpers; there are no per-feature classes. If the gaming
// WMI isn't accessible (not elevated) we keep the inherited generic ports and say why. RGB is the COL04
// controller on the Nitro AN18-61 with the matching EC firmware, and the EneHidController brick otherwise
// (the Infrastructure/Lighting RGB framework); hotkeys stay their own class.
public sealed partial class AcerDevice
{
    private const ulong LcdOn = 0x1000000000010, LcdOff = 0x10, LcdGetBit = 0x1000000000000;
    private const ulong UsbQuery = 0x4, UsbOff = 663300, UsbAt10 = 659204, UsbAt20 = 1314564, UsbAt30 = 1969924;
    private const ulong BlQuery = 0x88401, BlGetOn = 0x1E0000080000, BlGetOff = 0x80000, BlSetOn = 0x1E0000088402, BlSetOff = 0x88402;

    // GetGamingKBBacklight (method id 21): gmInput = 1; out gmReturn = 0 on success, gmOutput[2] = brightness.
    private const uint KbBacklightQuery = 1;
    private const int KbBrightnessByte = 2;

    private WmiInvoker _gaming = null!, _battery = null!, _apge = null!;

    // The EC HID channel that carries the real performance envelope on models that expose it; null elsewhere
    // (then SetProfile keeps doing WMI alone, exactly as before). See AcerEcHidController.
    private AcerEcHidController? _ec;

    partial void InitVendor(string? product)
    {
        Own(_gaming = new WmiInvoker("AcerGamingFunction"));
        if (!_gaming.Available)
        {
            StatusMessage = _gaming.LastError ?? "status.acer_wmi_unavailable";
            return;   // keep the inherited generic ports only
        }

        // Probe the EC HID interface before wiring profiles: on models that have it, a profile switch has to
        // drive it too or the power envelope never moves (see AcerEcHidController). Not owned when absent.
        var ec = new AcerEcHidController();
        if (ec.Available) Own(_ec = ec); else ec.Dispose();

        // The GPU power envelope as a control of its own (the owner's per-mode power level): the SAME EC channel,
        // offered as a port so the UI can pick a row without switching the profile. Declared only where the
        // channel exists — a model without it keeps the slot null and the row never appears. The write is the
        // controller's enqueue-only ApplyLevel, so it lands on the writer thread, never the UI's.
        if (_ec is { } envelopeEc) GpuPowerEnvelope = new EcPowerEnvelope(envelopeEc.ApplyLevel);

        // The profile set: Acer's WMI is the richer source on Windows, so it replaces the generic overlay port.
        // The traits come off the SAME table, handed over as its lookup — so the rows the UI shows and the class
        // and colours each row carries are one list rather than two that could drift (see ProfileTraits).
        PowerProfiles = new ProfilesPort(AcerProfiles.All, SelectableProfiles, CurrentProfile, SetProfile,
                                         new ProfileTraitsLookup(AcerProfiles.TraitsOf), AcerProfiles.IsAvailable);

        // Boot sync, EC-ONLY: the profile byte survives a reboot but the EC usage mode behind it does not, so
        // the machine can report Turbo while running the lowest power row. Push the mode matching whatever
        // profile the hardware reports — deliberately NOT a profile switch. Driving a full pp.Set() here (as
        // 0.28.0 did from LaptopService.ApplyStartupState) re-flashed the lightbar and raced the power-source
        // restore, producing a visible Balanced->Turbo->Eco cascade at every boot. This write is invisible: no
        // WMI write, no palette flash, and it cannot disagree with what the UI shows. See docs/power-an18-61.md.
        if (_ec != null && CurrentProfile() is { } cur) _ec.Apply(AcerProfiles.TraitsOf(cur).Kind);

        // The power source (barrel vs USB-C PD) rides the SAME EC channel, so it is declared only where that
        // channel exists — on a model without it the property stays null and the row never appears. The op maps
        // a failed read to Unknown (the row hides), never a guessed source. Read on a slow pool schedule, not
        // the 1 Hz battery poll: see AcerPowerSourceSchedule and AcerEcHidController.ReadPowerSource.
        if (_ec != null) Battery.PowerSource = () => _ec.ReadPowerSource() ?? PowerSource.Unknown;

        // The GPU-mode (MUX) switch, over the SAME gaming-WMI helpers the profiles use. The recovered interface
        // is selector 9 = capability, selector 2 = read, `(mode << 8) | 2` = write (see AcerGpuMux.cs for the
        // evidence and the safety posture). Built from the existing GmGet/GmSet so the port opens no WMI path of
        // its own; if selector 9 does not answer, the port comes back unsupported and the shared card says so.
        GpuMux = AcerGpuMux.Create(selector => GmGet(_gaming, "GetGamingMiscSetting", selector),
                                   packed => GmSet(_gaming, "SetGamingMiscSetting", packed));

        Sensors       = new SensorsPort(new AcerSysInfoSensors(Sensor).Read);
        FanControl    = new FanPort(new FanCapability(HasMax: true, HasCustom: true, HasGpuFan: true), SetFanMode, SetFanSpeeds);
        // The three settings this backend owns, DECLARED rather than parked in a slot of their own. Their keys
        // are the names the backend has always known them by — they were the Linuwu-Sense node names, which is
        // why they read like paths — so both OSes declare the same key for the same setting and a settings.json
        // written on one reads on the other. Windows talks WMI and has no node of that name; the key is the
        // backend's name for the setting, not a path.
        //
        // ONLY THIS HALF DECLARES THEM ANY MORE, and that is parity rather than a gap waiting to be filled:
        // mainline acer-wmi gives Linux the profiles, the fan/temperature telemetry and fan control (via the
        // installer's module parameters), and the Turbo key arrives there as a vendor HID report this app decodes
        // itself rather than as anything acer-wmi's cycle_gaming_thermal_profile handles (measured — see
        // AcerHotkeys.Linux.cs), but it has NO interface for LCD overdrive, the
        // keyboard-backlight timeout or USB charging in any configuration — so there is nothing on that side to
        // bind these three rows to, and the Linux backend says exactly that in one status line instead of
        // probing for a module. The keys stay HERE because they are the cross-OS settings.json contract: the bag
        // is persisted whole, so a settings.json written on Windows still carries them on Linux, where the rows
        // simply do not appear — and a Linux build that invented its own name for one of these settings would
        // break the pair. See docs/acer-linux.md.
        //
        // LCD overdrive is the one setting with no readback: its write (SetGamingProfile) returns a status byte,
        // so a row already knows whether it took, and reading the setting back would be a second EC transaction
        // the user hears as a second "click". What that costs is one read at startup — the row's prime — and
        // none per write.
        Declare(new FlagSetting { Key = "lcd_override", ReadbackVerifiesWrite = false,
                                  Port = new FlagPort(GetLcd, SetLcd) });

        Own(_battery = new WmiInvoker("BatteryControl"));
        // The firmware's own capability MASK decides which of the two properties this battery has: ReadStatus
        // reports uFunctionList, a bitmask of the modes the machine supports. Until wave 4b each bit gated a
        // nullable port of its own, which expressed the same presence — what changes is that it is now stated
        // as a property of the battery, so a battery that lacks one is visible as such rather than as a null
        // slot beside three others.
        var bm = _battery.Available ? BatteryWmi.ReadStatus(_battery, out _) : null;
        if (bm?.HealthAvail == true) Battery.ChargeLimit = new(GetChargeLimit, SetChargeLimit);
        if (bm?.CalibAvail == true)
        {
            var cycle = new CalibrationSession(BatteryInfo.ReadPowerState, GetCalibration, SetCalibration,
                () => IdleSleepRequest.TryAcquire("AcerHelper: battery calibration"), bm.Value.CalibOn);
            Own(cycle);
            Battery.Calibration = new(cycle.Read, cycle.Set);
        }

        Own(_apge = new WmiInvoker("APGeAction"));
        if (_apge.Available && UsbDecode(UiGet(_apge, UsbQuery)) >= 0)
            Declare(new ChoiceSetting { Key = "usb_charging", Port = new ChoicePort(UsbLevels, GetUsb, SetUsb) });
        var bl = _apge.Available ? UiGet(_apge, BlQuery) : ulong.MaxValue;
        var nitro = string.Equals(product, "Nitro AN18-61", StringComparison.OrdinalIgnoreCase);
        if (nitro && _ec != null && _model.Zones == 4 && _model.Lightbar && HasCol04Firmware())
        {
            if (Duration(bl) != null)
                Declare(new ChoiceSetting { Key = "backlight_timeout", Port = new ChoicePort(
                    [new("0", "level.off"), new("10", "power.duration_10s"), new("20", "power.duration_20s"),
                     new("30", "power.duration_30s")], () => Duration(UiGet(_apge, BlQuery)), SetDuration) });
            var controller = new Col04Controller(_ec, new WindowsCol04PaintStrategy(),
                ReadKbBrightness, PrepareKeyboardLevel);
            PrepareProfileIndicator = profile =>
            {
                if (AcerProfiles.TraitsOf(profile).FlashColor is { } color) controller.PrepareProfileColor(color);
            };
            WireCol04(controller);
        }
        else
        {
            if (bl is BlGetOn or BlGetOff)
                Declare(new FlagSetting { Key = "backlight_timeout", Port = new FlagPort(GetBacklight, SetBacklight) });
            WireRgb(ReadKbBrightness, nitro ? ApplyFallbackBrightness : null);
        }

        Own(Hotkeys = new AcerHotkeys());
    }

    /// <summary>Assemble the RGB device from the ENE HID controller and adopt it if it has any zones. The
    /// controller is the same brick as before; only the keyboard-brightness read-back and the AN18-61
    /// brightness fallback differ, so the backend passes those delegates in. Kept here because the Linux
    /// backend no longer uses the ENE transport: it drives the Nitro AN18-61 through COL04 on the EC instead.
    ///
    /// THE ZONES COME FROM THE MODEL, NOT FROM THE CONTROLLER'S PROBE: <c>EneHidController</c> builds them even
    /// when the device does not answer (see its ctor), so this adopts the RGB surface of a machine that HAS a lit
    /// keyboard even while that keyboard cannot be driven — a wedged controller must not remove the Lighting
    /// section, only mark it (see <see cref="IRgbDevice.Reachable"/>). The else branch is therefore the model's
    /// own "no RGB on this machine" case.</summary>
    private void WireRgb(Func<int?>? readKeyboardBrightness, Action<byte>? fallbackBrightness = null)
    {
        var rgb = new EneHidController(_model.Zones, _model.Lightbar, readKeyboardBrightness, fallbackBrightness);
        if (rgb.Zones.Count > 0) { var dev = new RgbDevice(rgb); Lighting = dev; Own(dev); }
        else rgb.Dispose();
    }

    private static bool HasCol04Firmware()
    {
        using var session = WmiSession.Connect(@"root\CIMV2", out _);
        using var bios = session?.QueryFirst("SELECT SMBIOSBIOSVersion, EmbeddedControllerMajorVersion, EmbeddedControllerMinorVersion FROM Win32_BIOS", out _);
        return bios?.GetString("SMBIOSBIOSVersion") == "V1.53" &&
            bios.GetInt("EmbeddedControllerMajorVersion") == 1 && bios.GetInt("EmbeddedControllerMinorVersion") == 8;
    }

    // ---- performance profiles (misc-setting indices 0x0B current / 0x0A supported-mask) ----
    private IReadOnlyList<PerformanceProfile> SelectableProfiles()
    {
        var o = GmGet(_gaming, "GetGamingMiscSetting", 0x0A);
        return (o & 0xFF) != 0 ? AcerProfiles.All : AcerProfiles.FromMask((byte)((o >> 8) & 0xFF));
    }

    private PerformanceProfile? CurrentProfile()
    {
        var o = GmGet(_gaming, "GetGamingMiscSetting", 0x0B);
        return (o & 0xFF) != 0 ? null : AcerProfiles.ToDomain((byte)((o >> 8) & 0xFF));
    }

    // TWO channels, both needed. The WMI byte is what the EC reports back as "current profile", so the tray,
    // the per-mode presets and the lightbar palette all follow it. The EC HID usage mode is what actually moves
    // the power envelope (GPU TGP/CTGP + CPU limits) on models that expose it — on the AN18-61 the WMI byte
    // alone leaves the dGPU at its bare vBIOS default. They are independent; the EC write is only enqueued
    // (it lands on the controller's writer thread), so it cannot slow this call down. See docs/power-an18-61.md.
    private (bool, string?) SetProfile(PerformanceProfile p)
    {
        _ec?.Apply(AcerProfiles.TraitsOf(p).Kind);
        return GmSet(_gaming, "SetGamingMiscSetting", 0x0B | ((ulong)AcerProfiles.ToByte(p) << 8));
    }

    // ---- sensors ----
    // The four channels, read as the EC's own sysinfo ids and assembled by AcerSysInfoSensors — which owns the
    // rules (the temperature hold, one per channel, and the absent fallback) in an un-suffixed, tested file. THE
    // FAN ROWS ARE NOT HELD: 0 rpm is a real reading (the fans stop at idle) and the UI must show it, while a 0
    // on a TEMPERATURE row means the channel is not answering — the owner's "GPU часто показывает 0 градусов".
    // There is no generic substitute to fall back to on Windows (the generic base wires no sensors at all), so the
    // row carries -1 until the channel answers. See AcerSysInfoSensors.
    private int Sensor(ulong id, bool word)
    {
        var o = GmGet(_gaming, "GetGamingSysInfo", 0x0001 | (id << 8));
        return (o & 0xFF) != 0 ? -1 : (int)((o >> 8) & (word ? 0xFFFFUL : 0xFFUL));
    }

    // ---- fans (GPU uses different ids for behaviour 0x08 vs speed 0x04) ----
    private (bool, string?) SetFanMode(FanMode m)
        => GmSet(_gaming, "SetGamingFanBehavior", 0x09 | ((ulong)(byte)m << 16) | ((ulong)(byte)m << 22));

    private (bool, string?) SetFanSpeeds(byte cpu, byte gpu)
    {
        var a = GmSet(_gaming, "SetGamingFanSpeed", 0x01 | ((ulong)cpu << 8));
        return a.ok ? GmSet(_gaming, "SetGamingFanSpeed", 0x04 | ((ulong)gpu << 8)) : a;
    }

    // ---- LCD overdrive ----
    private bool GetLcd()
    {
        // Status byte first: the failure sentinel (all-ones) has LcdGetBit set, so an unchecked read
        // would report overdrive "on" whenever the WMI call fails.
        var o = GmGet(_gaming, "GetGamingProfile", 0x00);
        return (o & 0xFF) == 0 && (o & LcdGetBit) != 0;
    }
    private (bool, string?) SetLcd(bool on) => GmSet(_gaming, "SetGamingProfile", on ? LcdOn : LcdOff);

    // ---- battery health (charge limit / calibration; differ only by mask) ----
    private bool GetChargeLimit() => BatteryWmi.ReadStatus(_battery, out _)?.HealthOn ?? false;
    private (bool, string?) SetChargeLimit(bool on) => BatteryWmi.SetControl(_battery, BatteryWmi.HealthMode, on);
    private bool? GetCalibration() => BatteryWmi.ReadStatus(_battery, out _) is { CalibAvail: true } status
        ? status.CalibOn : null;
    private (bool, string?) SetCalibration(bool on) => BatteryWmi.SetControl(_battery, BatteryWmi.CalibrationMode, on);

    // ---- USB charging / keyboard-backlight timeout (APGeAction) ----
    // Ids are the battery-threshold percentages ("0" = off): charging stops once the battery drops there.
    // The UsbLevels list itself is shared (see AcerDevice.cs).
    private string? GetUsb() => Math.Max(0, UsbDecode(UiGet(_apge, UsbQuery))).ToString();
    private (bool, string?) SetUsb(string id) => UiSet(_apge, id switch { "10" => UsbAt10, "20" => UsbAt20, "30" => UsbAt30, _ => UsbOff });
    private bool GetBacklight() => UiGet(_apge, BlQuery) == BlGetOn;
    private (bool, string?) SetBacklight(bool on) => UiSet(_apge, on ? BlSetOn : BlSetOff);

    internal static string? Duration(ulong value) => value switch
    {
        BlGetOff => "0", 0x0A0000080000 => "10", 0x140000080000 => "20", BlGetOn => "30", _ => null
    };

    private (bool, string?) SetDuration(string id)
    {
        if (_ec == null || id is not ("0" or "10" or "20" or "30")) return (false, null);
        bool ok = false;
        _ec.LightingTransaction(() =>
        {
            var current = Duration(UiGet(_apge, BlQuery));
            if (current == null) return;
            if (id == current) { ok = true; return; }
            if (id == "0") { ok = SetBacklight(false).Item1; return; }
            // The existing APGeAction switch enables the standard 30 s policy.
            // The COL01 codec deliberately refuses a disabled input.
            if (current == "0" && !SetBacklight(true).Item1) return;
            ok = (current == "0" && id == "30") || _ec.SetLightingTimer(byte.Parse(id));
            if (!ok && current == "0") SetBacklight(false);
        });
        return (ok, null);
    }

    // ---- RGB keyboard brightness read-back (via the gaming WMI; the RGB itself is a write-only HID
    // controller — see EneHidController). Injected into the keyboard RgbZone so the UI can sync to Fn keys. ----
    private byte[]? ReadKbState()
    {
        try
        {
            using var o = _gaming.Invoke("GetGamingKBBacklight", new Dictionary<string, object> { ["gmInput"] = KbBacklightQuery });
            if (o == null || o.GetByte("gmReturn") != 0) return null;
            return o.GetBytes("gmOutput");
        }
        catch { return null; }
    }

    private int? ReadKbBrightness() => ReadKbState() is { Length: > KbBrightnessByte } d
        ? Math.Min(d[KbBrightnessByte], (byte)100) : null;

    // AN18-61: the EC can still accept brightness while ENEK5130 is in Code 10.
    // Read first so a four-zone paint only triggers one change and the EC keeps its own effect.
    private void PrepareKeyboardLevel(byte brightness)
    {
        ApplyFallbackBrightness(brightness);
        // COL01 can select Wave. The worker must always follow this step
        // with the saved mode and an explicit apply in the COL04 session.
        if (brightness != 0 && _ec?.SetLightingTimer() != true)
            System.Diagnostics.Trace.WriteLine("COL01 timer rearm skipped or unconfirmed.");
    }

    private void ApplyFallbackBrightness(byte brightness)
    {
        if (BrightnessCommand(ReadKbState(), brightness) is { } command)
            _gaming.Invoke("SetGamingKBBacklight", "gmInput", command, "gmOutput");
    }

    internal static byte[]? BrightnessCommand(byte[]? state, byte brightness)
    {
        if (state is not { Length: 15 } || state[KbBrightnessByte] > 100 ||
            brightness > 100 || state[KbBrightnessByte] == brightness) return null;

        byte[] command = [.. state, 0]; // Get returns 15 bytes; Set expects 16
        command[KbBrightnessByte] = brightness;
        command[9] = 1; // apply
        return command;
    }

    // ---- WMI call helpers ----
    // Gaming: one gmInput -> gmOutput; low byte = status (0 = ok), the rest is the value. APGeAction uses
    // uiInput -> uiOutput (GetFunction returns a raw magic value; SetFunction has no status). Invoke returns
    // null when the WMI call itself failed — that maps to the all-ones sentinel (status byte 0xFF), NEVER to
    // 0, which the protocol would read as success-with-value-0 (e.g. "current profile is Quiet").
    private static ulong GmGet(WmiInvoker w, string method, ulong gmInput)
    {
        try { return w.Invoke(method, "gmInput", gmInput, "gmOutput") ?? ulong.MaxValue; }
        catch { return ulong.MaxValue; }
    }

    private static (bool ok, string? error) GmSet(WmiInvoker w, string method, ulong gmInput)
    {
        try
        {
            var o = w.Invoke(method, "gmInput", gmInput, "gmOutput");
            if (o == null) return (false, w.LastError ?? $"{method} failed (WMI)");
            return (o & 0xFF) == 0 ? (true, null) : (false, $"{method} status={o & 0xFF}");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    private static ulong UiGet(WmiInvoker w, ulong uiInput)
    {
        try { return w.Invoke("GetFunction", "uiInput", uiInput, "uiOutput") ?? ulong.MaxValue; }
        catch { return ulong.MaxValue; }
    }

    private static (bool ok, string? error) UiSet(WmiInvoker w, ulong uiInput)
    {
        try
        {
            // SetFunction has no status in its output, but a null result means the WMI call itself failed.
            return w.Invoke("SetFunction", "uiInput", uiInput, "uiOutput") != null
                ? (true, null) : (false, w.LastError ?? "SetFunction failed (WMI)");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    private static int UsbDecode(ulong r) => r switch { UsbOff => 0, UsbAt10 => 10, UsbAt20 => 20, UsbAt30 => 30, _ => -1 };
}
