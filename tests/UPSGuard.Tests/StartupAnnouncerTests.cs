using UPSGuard.Core.Lifecycle;

namespace UPSGuard.Tests;

public class StartupAnnouncerTests
{
    private static string TempFile() =>
        Path.Combine(Path.GetTempPath(), $"upsguard-announce-{Guid.NewGuid():N}.json");

    [Fact]
    public void Only_the_first_start_in_a_boot_announces()
    {
        var file = TempFile();
        try
        {
            Assert.True(StartupAnnouncer.AnnounceThisBoot(file, 1000));
            Assert.False(StartupAnnouncer.AnnounceThisBoot(file, 1000));
            Assert.False(StartupAnnouncer.AnnounceThisBoot(file, 1050));
            Assert.True(StartupAnnouncer.AnnounceThisBoot(file, 2000));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void A_missing_marker_announces_and_an_unreadable_one_does_not_crash()
    {
        var file = TempFile();
        try
        {
            File.WriteAllText(file, "not json");
            Assert.True(StartupAnnouncer.AnnounceThisBoot(file, 1000));
            Assert.False(StartupAnnouncer.AnnounceThisBoot(file, 1000));
        }
        finally
        {
            File.Delete(file);
        }
    }
}
