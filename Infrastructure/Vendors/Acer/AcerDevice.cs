using AcerHelper.Domain;
using AcerHelper.Infrastructure.Lighting;
using AcerHelper.Infrastructure.Vendors.Generic;

namespace AcerHelper.Infrastructure.Vendors.Acer;

/// <summary>
/// The Acer device: extends <see cref="GenericDevice"/> and relies on it for the common OS-level ports
/// (battery telemetry, autostart, and on Windows blue-light/clamshell). DeviceFactory constructs it by DMI
/// manufacturer; from there this class owns ALL Acer creation — transports + per-feature probing + wiring —
/// in <see cref="InitVendor"/> (per-OS). It only overrides the generic profiles/sensors where Acer's are
/// richer, and adds the proprietary ports; anything whose transport/node isn't available stays null so the
/// generic behaviour shows through (rely on Generic where possible).
/// </summary>
public sealed partial class AcerDevice : GenericDevice
{
    private readonly AcerModel _model;

    public AcerDevice(string? product) : base(status: null)
    {
        _model = AcerModels.Detect(product);
        VendorName = _model.Name;

        // The shared GPU-MUX port starts as the clean refusal. The Windows half replaces it with the probed
        // `AcerGamingFunction` port when its capability selector answers (see AcerGpuMux.cs); Linux has no MUX
        // interface in mainline acer-wmi and keeps the refusal. Attaching the port either way (rather than
        // leaving the slot null) is what lets the shared card state the refusal instead of silently omitting
        // the capability.
        GpuMux = AcerGpuMux.Unsupported;
        InitVendor(product);
    }

    /// <summary>Per-OS: create the Acer transports and wire the proprietary ports. Windows talks WMI; Linux
    /// uses hidraw for RGB and the EC envelope, and the mainline acer-wmi interfaces for everything else — the
    /// vendor handler's OWN platform-profile class node for the profile set (addressed by vendor token, never
    /// the legacy ACPI alias, which fans out to every handler and has no readable state) and its hwmon chip for
    /// fans and temperatures. Both come up from the module parameters the installer writes, so there is no
    /// out-of-tree module anywhere in this backend. See AcerDevice.Windows.cs / AcerDevice.Linux.cs.</summary>
    partial void InitVendor(string? product);

    // USB-charging levels (ids = battery-threshold percentages, "0" = off). OS-agnostic — the same choices
    // on both backends — so it lives here rather than duplicated in each InitVendor.
    private static readonly ChoiceOption[] UsbLevels =
        [new("0", "level.off"), new("10", "10%"), new("20", "20%"), new("30", "30%")];

    /// <summary>Assemble the RGB device from the ENE HID controller and adopt it if it has any zones. The
    /// controller is the same brick on both OSes (same device + packets); only the keyboard-brightness
    /// read-back differs (gaming WMI on Windows, none on Linux — it's a write-only HID device), so the
    /// per-OS InitVendor passes that delegate in. Kept here so a change to the adopt/dispose handling is
    /// made once.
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
}
