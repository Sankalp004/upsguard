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

        var text = ExitMarkerStore.DescribePrevious(marker);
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
