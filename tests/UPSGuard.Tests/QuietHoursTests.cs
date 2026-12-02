using UPSGuard.Core.Config;
using UPSGuard.Core.Quiet;

namespace UPSGuard.Tests;

public class QuietHoursTests
{
    private static DndConfig Dnd(string start = "22:00", string end = "07:00") => new()
    {
        Enabled = true,
        Start = start,
        End = end,
        Mode = QuietHours.ModeSilent,
    };

    [Fact]
    public void Overnight_window_wraps_midnight()
    {
        var window = Dnd();
        Assert.True(QuietHours.InSchedule(window, new DateTime(2026, 1, 5, 23, 0, 0)));
        Assert.True(QuietHours.InSchedule(window, new DateTime(2026, 1, 6, 6, 59, 0)));
        Assert.False(QuietHours.InSchedule(window, new DateTime(2026, 1, 6, 12, 0, 0)));
    }

    [Fact]
    public void Daytime_window_does_not_wrap()
    {
        var window = Dnd("09:00", "17:00");
        Assert.True(QuietHours.InSchedule(window, new DateTime(2026, 1, 5, 12, 0, 0)));
        Assert.False(QuietHours.InSchedule(window, new DateTime(2026, 1, 5, 18, 0, 0)));
    }

    [Fact]
    public void Disabled_schedule_is_never_active()
    {
        var window = Dnd();
        window.Enabled = false;
        Assert.False(QuietHours.InSchedule(window, new DateTime(2026, 1, 5, 23, 0, 0)));
    }

    [Fact]
    public void Silent_mode_still_shows_the_toast_but_keeps_critical_beep()
    {
        var window = Dnd();
        window.KeepCritical = true;
        var at = new DateTime(2026, 1, 5, 23, 0, 0);
        Assert.Equal(AlarmAction.Mute, QuietHours.ActionFor(window, critical: false, at));
        Assert.Equal(AlarmAction.Normal, QuietHours.ActionFor(window, critical: true, at));
    }

    [Fact]
    public void All_mode_drops_the_toast_without_keep_critical()
    {
        var window = Dnd();
        window.Mode = QuietHours.ModeAll;
        var at = new DateTime(2026, 1, 5, 23, 0, 0);
        Assert.Equal(AlarmAction.Drop, QuietHours.ActionFor(window, critical: true, at));
    }

    [Theory]
    [InlineData("22:00", 1320)]
    [InlineData("7:05", 425)]
    [InlineData("", 60)]
    [InlineData("24:00", 60)]
    public void Hhmm_parsing_uses_the_fallback_for_bad_values(string text, int expected)
    {
        Assert.Equal(expected, QuietHours.ParseHhmm(text, 60));
    }
}
