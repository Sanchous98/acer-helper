namespace AcerHelper.Infrastructure;

/// <summary>The app-side serialisation of the Acer hardware paths that share the SMU/EC/HID bus: the SMU mailbox
/// (Curve Optimizer), the EC HID channel (power envelope) and the ENE HID channel (RGB lighting). Keeping these
/// three writers from overlapping is the invariant.
///
/// This lock is only the app-side half. amdgpu drives the same SMU from the kernel, outside any userspace lock, so
/// the gate cannot serialise the kernel's traffic — it serialises OUR writers. The automatic CO re-apply in the
/// startup/resume/mode schedules (Application/ReapplyPlan.cs) therefore depends on those paths staying inside
/// this gate.</summary>
internal static class HardwareSerial
{
    internal static readonly object Gate = new();
}
