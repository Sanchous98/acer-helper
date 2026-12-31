namespace AcerHelper.Infrastructure.Vendors.Acer;

/// <summary>Per-backend lighting behaviour. The codec and the queue are shared;
/// the device composition chooses the capabilities available on its transport.</summary>
internal sealed record Col04PaintPolicy(bool StagePalette, bool CheckIdleLevel)
{
    internal static readonly Col04PaintPolicy Direct = new(StagePalette: false, CheckIdleLevel: false);
    internal static readonly Col04PaintPolicy WithIdleWake = new(StagePalette: true, CheckIdleLevel: true);
}
