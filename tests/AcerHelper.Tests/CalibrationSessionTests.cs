using AcerHelper.Application;
using AcerHelper.Domain;

namespace AcerHelper.Tests;

public class CalibrationSessionTests
{
    private sealed class Request : IDisposable
    {
        public int Releases { get; private set; }
        public void Dispose() => Releases++;
    }

    [Theory]
    [InlineData(BatteryState.Unknown)]
    [InlineData(BatteryState.Discharging)]
    public void StartRequiresFreshPowerEvenWhenCalledOutsideTheUi(BatteryState state)
    {
        using var session = new CalibrationSession(() => state, () => false,
            _ => throw new InvalidOperationException(), () => throw new InvalidOperationException());
        Assert.False(session.Set(true).ok);
    }

    [Theory]
    [InlineData(BatteryState.Charging)]
    [InlineData(BatteryState.Idle)]
    public void HoldSpansDischargeAndTransientReadFailureUntilFirmwareEndsCycle(BatteryState state)
    {
        var request = new Request();
        int acquisitions = 0;
        bool? active = false;
        using var session = new CalibrationSession(() => state, () => active,
            on => { active = on; return (true, null); }, () => { acquisitions++; return request; });
        Assert.True(session.Set(true).ok);
        state = BatteryState.Discharging;
        Assert.True(session.Read());
        active = null;
        Assert.True(session.Read());
        Assert.Equal(0, request.Releases);
        Assert.Equal(1, acquisitions);
        active = false;
        Assert.False(session.Read());
        Assert.Equal(1, request.Releases);
    }

    [Fact]
    public void StartupStatusSurvivesAMissingFirstRefresh()
    {
        var request = new Request();
        int acquisitions = 0;
        using var session = new CalibrationSession(() => BatteryState.Unknown, () => null,
            _ => throw new InvalidOperationException(), () => { acquisitions++; return request; }, initiallyActive: true);
        Assert.Equal(1, acquisitions);
        Assert.True(session.Read());
        Assert.Equal(0, request.Releases);
    }

    [Fact]
    public void ReopenedAppAcquiresOnceAndRefusedStopKeepsTheRequest()
    {
        var request = new Request();
        bool running = true;
        using var session = new CalibrationSession(() => BatteryState.Discharging, () => running,
            _ => (true, null), () => request);
        Assert.True(session.Read());
        Assert.False(session.Set(false).ok);
        Assert.Equal(0, request.Releases);
        running = false;
        Assert.True(session.Set(false).ok);
        Assert.Equal(1, request.Releases);
    }

    [Fact]
    public void ExitingReleasesOnceWithoutCancellingTheFirmwareCycle()
    {
        var request = new Request();
        var session = new CalibrationSession(() => BatteryState.Idle, () => true,
            _ => throw new InvalidOperationException(), () => request);
        Assert.True(session.Read());
        session.Dispose();
        session.Dispose();
        Assert.False(session.Read());
        Assert.Equal(1, request.Releases);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedOrIgnoredStartReleasesRequest(bool accepted)
    {
        var request = new Request();
        using var session = new CalibrationSession(() => BatteryState.Idle, () => false,
            _ => (accepted, null), () => request);
        Assert.False(session.Set(true).ok);
        Assert.False(session.Read());
        Assert.Equal(1, request.Releases);
    }

    [Fact]
    public void CannotStartWhenWindowsRefusesTheSleepRequest()
    {
        using var session = new CalibrationSession(() => BatteryState.Idle, () => false,
            _ => throw new InvalidOperationException(), () => null);
        Assert.False(session.Set(true).ok);
    }
}
