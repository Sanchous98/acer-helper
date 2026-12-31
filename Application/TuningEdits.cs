namespace AcerHelper.Application;

/// <summary>Editing commands bound to the presets displayed together in the tuning panel.</summary>
public sealed record TuningEdits(ApplyGpuOffsets Offsets, ApplyGpuPower GpuPower,
    ApplyCpuPowerOverlay CpuPower, ApplyUndervolt Undervolt);
