using System.Runtime.CompilerServices;

namespace AcerHelper.Tests;

/// <summary>THE iGPU RAIL IS OFF IN PRODUCTION, ON BOTH OSES. The policy keeps the optional RSMU path for its own
/// unit tests, so a transport that forgets to pass <c>includeGpuDomain: false</c> would silently bring the rail back
/// into the UI and the mailbox. These files are excluded from the test TFM (they are per-OS I/O), which is exactly
/// why the guard reads them as source: the claim is about the constructor call each transport makes.</summary>
public class CurveOptimizerWiringTests
{
    private static string Root([CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    [Theory]
    [InlineData("Infrastructure/Vendors/Generic/RyzenCurveOptimizer.Windows.cs")]
    public void TheProductionTransportsDoNotOfferTheGpuRail(string relativePath)
    {
        var path = Path.Combine(Root(), relativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(path), $"the transport file '{relativePath}' is gone");
        Assert.Contains("includeGpuDomain: false", File.ReadAllText(path), StringComparison.Ordinal);
    }

    /// <summary>THE LINUX UNDERVOLT MODULE IS REMOVED FOR NOW. The raw smn mailbox path can hang the machine
    /// at startup whenever any undervolt preset exists, so the Linux backend must not create the Curve Optimizer
    /// port, and the Linux transport file must stay gone until the cause is understood. Windows CO is unchanged.
    /// </summary>
    [Fact]
    public void TheLinuxUndervoltTransportStaysRemoved()
    {
        var root = Root();
        var transport = Path.Combine(root, "Infrastructure", "Vendors", "Generic", "RyzenCurveOptimizer.Linux.cs");
        Assert.False(File.Exists(transport), "RyzenCurveOptimizer.Linux.cs is back — do not re-enable Linux CO before the startup hang is fixed");

        var wiring = Path.Combine(root, "Infrastructure", "Vendors", "Generic", "GenericDevice.Linux.cs");
        Assert.True(File.Exists(wiring), "GenericDevice.Linux.cs is missing");
        var source = File.ReadAllText(wiring);
        Assert.DoesNotContain("RyzenCurveOptimizer", source, StringComparison.Ordinal);
        Assert.DoesNotContain("CurveOptimizer =", source, StringComparison.Ordinal);
    }
}
