using UPSGuard.Core.Lifecycle;

namespace UPSGuard.Tests;

public class ExitMarkerTests
{
    [Fact]
    public void Missing_marker_is_null()
    {
        if (File.Exists(Core.AppPaths.LastExitFile))
            File.Delete(Core.AppPaths.LastExitFile);
        Assert.Null(ExitMarkerStore.Read());
    }

    [Fact]
    public void Running_marker_round_trips_and_reports_an_unclean_exit()
    {
        ExitMarkerStore.Write(false, "running", newRun: true);
        var marker = ExitMarkerStore.Read();
        Assert.NotNull(marker);
        Assert.False(marker!.Clean);
        Assert.Equal("running", marker.Reason);
        Assert.NotNull(marker.Started);
    }

    [Fact]
    public void A_run_that_lasted_hours_reads_as_a_power_loss()
    {
        var started = DateTimeOffset.Now.AddDays(-1);
        var marker = new ExitMarker(false, "running", started, started.AddHours(2));
        var text = ExitMarkerStore.DescribePrevious(marker, DateTimeOffset.Now.AddDays(-1).AddMinutes(-1));
        Assert.Contains("NO CLEAN SHUTDOWN", text);
    }

    [Fact]
    public void A_restart_seconds_after_boot_is_not_a_power_loss()
    {
        var now = DateTimeOffset.Now;
        var marker = new ExitMarker(false, "running", now.AddMinutes(-2),
            now.AddMinutes(-2).AddSeconds(20));
        var text = ExitMarkerStore.DescribePrevious(marker, now.AddMinutes(-10));
        Assert.DoesNotContain("NO CLEAN SHUTDOWN", text);
        Assert.Contains("not a power loss", text);
    }

    [Fact]
    public void A_short_run_before_this_boot_still_reads_as_a_power_loss()
    {
        var now = DateTimeOffset.Now;
        var marker = new ExitMarker(false, "running", now.AddMinutes(-20),
            now.AddMinutes(-20).AddSeconds(30));
        var text = ExitMarkerStore.DescribePrevious(marker, now.AddMinutes(-10));
        Assert.Contains("NO CLEAN SHUTDOWN", text);
    }

    [Fact]
    public void Clean_marker_keeps_its_reason()
    {
        ExitMarkerStore.Write(true, "restart");
        var marker = ExitMarkerStore.Read()!;
        Assert.True(marker.Clean);
        Assert.Contains("clean (restart)", ExitMarkerStore.DescribePrevious(marker));
    }
}
