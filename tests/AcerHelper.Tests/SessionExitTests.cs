using AcerHelper.Infrastructure.Vendors.Generic;
using Xunit;

namespace AcerHelper.Tests;

public class SessionExitTests
{
#if WINDOWS
    [Fact]
    public void WindowsTokenIdentifiesCurrentLogon()
    {
        var id = SessionExit.CurrentLogon();
        Assert.NotNull(id);
        Assert.Equal(id, SessionExit.CurrentLogon());
    }
#endif
    [Fact]
    public void TrayExitBlocksRepeatedTriggersUntilManualLaunchOrNextLogon()
    {
        string? stopped = "login1";
        bool Launch(bool scheduled, string login = "login1") =>
            SessionExit.AllowLaunch(scheduled, login, stopped, () => stopped = null);
        Assert.False(Launch(true));
        Assert.False(Launch(true));
        Assert.True(Launch(true, "login2"));
        Assert.True(Launch(false));
        Assert.Null(stopped);
        Assert.True(Launch(true)); // crash after manual relaunch
    }
}
