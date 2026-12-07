namespace AcerHelper.Infrastructure;

/// <summary>The app-side serialisation of the Acer hardware paths that were measured to wedge amdgpu's SMU when
/// they overlap: the SMU mailbox (Curve Optimizer), the EC HID channel (power envelope) and the ENE HID channel
/// (RGB lighting). The failure is a timing race — any one path alone, and any pair, were stable in the isolation
/// runs; all three together wedged the iGPU with "amdgpu: SMU: No response".
///
/// This lock is only the app-side half. amdgpu drives the same SMU from the kernel, outside any userspace lock,
/// which is why the automatic Curve Optimizer re-apply is separately removed from the startup/resume/mode
/// schedules (Application/ReapplyPlan.cs): a lock can serialise our three writers, not the kernel's.</summary>
internal static class HardwareSerial
{
    internal static readonly object Gate = new();
}
