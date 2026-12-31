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
    /// uses hidraw for the EC envelope and COL04 lighting, and the mainline acer-wmi interfaces for everything else — the
    /// vendor handler's OWN platform-profile class node for the profile set (addressed by vendor token, never
    /// the legacy ACPI alias, which fans out to every handler and has no readable state) and its hwmon chip for
    /// fans and temperatures. Both come up from the module parameters the installer writes, so there is no
    /// out-of-tree module anywhere in this backend. See AcerDevice.Windows.cs / AcerDevice.Linux.cs.</summary>
    partial void InitVendor(string? product);

    // USB-charging levels (ids = battery-threshold percentages, "0" = off). OS-agnostic — the same choices
    // on both backends — so it lives here rather than duplicated in each InitVendor.
    private static readonly ChoiceOption[] UsbLevels =
        [new("0", "level.off"), new("10", "10%"), new("20", "20%"), new("30", "30%")];

    /// <summary>The COL04 lighting controller when this backend drives lighting through the EC; disposed before
    /// the EC/WMI transports so its worker stops before the handles it uses go away.</summary>
    private RgbDevice? _col04;

    private void WireCol04(Col04Controller controller)
    {
        Lighting = _col04 = new RgbDevice(controller);
    }

    public override void Dispose()
    {
        _col04?.Dispose();
        base.Dispose();
    }
}
