using UPSGuard.Core.Watchdog;

namespace UPSGuard.Tests;

public class WatchdogTests
{
    [Fact]
    public void Restarts_only_when_gone_and_not_exiting()
    {
        Assert.Equal(WatchdogDecision.Start, Watchdog.Decide(false, false, true));
    }

    [Theory]
    [InlineData(true, false, true, WatchdogDecision.SkipExitRequested)]
    [InlineData(false, true, true, WatchdogDecision.SkipRunning)]
    [InlineData(false, false, false, WatchdogDecision.SkipNoExe)]
    [InlineData(true, true, false, WatchdogDecision.SkipNoExe)]
    public void Skips_when_there_is_a_reason(
        bool exitRequested, bool running, bool exeExists, WatchdogDecision expected)
    {
        Assert.Equal(expected, Watchdog.Decide(exitRequested, running, exeExists));
    }
}
