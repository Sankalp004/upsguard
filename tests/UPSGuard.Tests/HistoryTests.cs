using UPSGuard.Core.History;

namespace UPSGuard.Tests;

public class HistoryTests
{
    private static string NewPath() =>
        Path.Combine(Path.GetTempPath(), $"upsguard-history-{Guid.NewGuid():N}.jsonl");

    [Fact]
    public void Summary_counts_outages_and_durations()
    {
        var path = NewPath();
        try
        {
            var history = new OutageHistory(path);
            history.Record(HistoryKind.Outage, "plug 1 unreachable");
            history.Record(HistoryKind.Restored, "power restored", 120);
            history.Record(HistoryKind.Partial, "one of two sensors missing");
            history.Record(HistoryKind.Outage, "plug 1 unreachable");
            history.Record(HistoryKind.Cancelled, "cancelled remotely");
            history.Record(HistoryKind.Restored, "power restored", 300);

            var summary = history.Summary();

            Assert.Equal(2, summary.Outages);
            Assert.Equal(1, summary.PartialOutages);
            Assert.Equal(2, summary.Restores);
            Assert.Equal(1, summary.Cancels);
            Assert.Equal(TimeSpan.FromSeconds(420), summary.TotalOutage);
            Assert.Equal(TimeSpan.FromSeconds(300), summary.LongestOutage);
            Assert.Equal(300, summary.LastOutageSeconds);
            Assert.True(summary.HasData);
            Assert.Equal(HistoryKind.Restored, summary.Recent[0].Kind);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void An_ongoing_outage_is_counted_as_still_active()
    {
        var path = NewPath();
        try
        {
            var history = new OutageHistory(path);
            history.Record(HistoryKind.Outage, "all sensors down");

            var summary = history.Summary();

            Assert.Equal(1, summary.Outages);
            Assert.NotNull(summary.LastOutageAt);
            Assert.NotNull(summary.LastOutageSeconds);
            Assert.True(summary.TotalOutage >= TimeSpan.Zero);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void A_half_written_line_does_not_lose_the_journal()
    {
        var path = NewPath();
        try
        {
            var history = new OutageHistory(path);
            history.Record(HistoryKind.Outage, "first");
            File.AppendAllText(path, "{ this is not json" + Environment.NewLine);
            history.Record(HistoryKind.Restored, "back", 60);

            var entries = history.Load();

            Assert.Equal(2, entries.Count);
            Assert.Equal(HistoryKind.Outage, entries[0].Kind);
            Assert.Equal(HistoryKind.Restored, entries[1].Kind);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public void Format_duration_is_human_readable()
    {
        Assert.Equal("8s", HistoryEntry.FormatDuration(TimeSpan.FromSeconds(8)));
        Assert.Equal("2m 05s", HistoryEntry.FormatDuration(TimeSpan.FromSeconds(125)));
        Assert.Equal("1h 02m", HistoryEntry.FormatDuration(TimeSpan.FromMinutes(62)));
        Assert.Equal("2d 3h 04m", HistoryEntry.FormatDuration(
            TimeSpan.FromDays(2) + TimeSpan.FromHours(3) + TimeSpan.FromMinutes(4)));
    }
}
