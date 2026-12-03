using UPSGuard.Core;
using UPSGuard.Core.Telegram;
using UPSGuard.Core.Updates;

namespace UPSGuard.Tests;

public class BotScreensTests
{
    private const long Owner = 42;

    private static (CommandRouter Router, FakeBotHost Host) Build()
    {
        var host = new FakeBotHost();
        var log = new Log(Path.Combine(Path.GetTempPath(), "upsguard-router-tests.log"));
        return (new CommandRouter(host, log), host);
    }

    private static HashSet<string> AllRights() =>
        new(Permissions.Catalog.Keys, StringComparer.OrdinalIgnoreCase);

    private static HashSet<string> ViewOnly() =>
        new(StringComparer.OrdinalIgnoreCase) { "view" };

    private static IEnumerable<string> Data(Reply reply) =>
        (reply.Buttons ?? Array.Empty<IReadOnlyList<TgButton>>())
        .SelectMany(row => row)
        .Select(button => button.Data);

    [Fact]
    public void Start_opens_the_tap_through_home_screen()
    {
        var (router, _) = Build();
        var reply = router.Handle("/start", Owner, AllRights(), true, "Owner");

        Assert.Contains("UPSGuard", reply.Text);
        Assert.Contains("menu:status", Data(reply));
        Assert.Contains("menu:power", Data(reply));
    }

    [Fact]
    public void Every_home_button_is_answerable()
    {
        var (router, _) = Build();
        var home = router.Handle("menu:home", Owner, AllRights(), true, "Owner");

        foreach (var callback in Data(home))
        {
            var reply = router.Handle(callback, Owner, AllRights(), true, "Owner");
            Assert.DoesNotContain("no longer valid", reply.Text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Unknown", reply.Text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Rdp_confirmation_accepts_the_person_who_asked()
    {
        var (router, host) = Build();
        var offer = router.Handle("menu:rdpdisc", Owner, AllRights(), true, "Owner");
        var yes = Data(offer).Single(data => data.StartsWith("cmd:yes:", StringComparison.Ordinal));

        var done = router.Handle(yes, Owner, AllRights(), true, "Owner");

        Assert.Contains("Disconnected", done.Text);
        Assert.Contains("disconnect-rdp", host.Calls);
    }

    [Fact]
    public void Slash_rdp_disconnect_also_accepts_the_sender()
    {
        var (router, host) = Build();
        var offer = router.Handle("/rdp disconnect", Owner, AllRights(), true, "Owner");
        var yes = Data(offer).Single(data => data.StartsWith("cmd:yes:", StringComparison.Ordinal));

        var done = router.Handle(yes, Owner, AllRights(), true, "Owner");

        Assert.Contains("Disconnected", done.Text);
        Assert.Contains("disconnect-rdp", host.Calls);
    }

    [Fact]
    public void Audio_screen_offers_tappable_devices()
    {
        var (router, _) = Build();
        var reply = router.Handle("menu:audio", Owner, AllRights(), true, "Owner");

        Assert.Contains("audio:1", Data(reply));
        Assert.Contains("audio:2", Data(reply));
        Assert.Contains("menu:audiolocal", Data(reply));
        Assert.Contains("menu:audiosteam", Data(reply));
    }

    [Fact]
    public void Rename_flow_prompts_for_one_message_and_uses_it()
    {
        var (router, host) = Build();
        var picker = router.Handle("menu:rename", Owner, AllRights(), true, "Owner");
        Assert.Contains("name:1", Data(picker));

        var prompt = router.Handle("name:1", Owner, AllRights(), true, "Owner");
        Assert.Contains("Send the new name", prompt.Text);

        var applied = router.TryPendingInput(Owner, "Desk sensor", AllRights(), true);
        Assert.NotNull(applied);
        Assert.Equal("Desk sensor", host.RenamedTo);
    }

    [Fact]
    public void Shutdown_is_two_taps_and_passes_the_delay()
    {
        var (router, host) = Build();
        var picker = router.Handle("menu:powershutdown", Owner, AllRights(), true, "Owner");
        Assert.Contains("shut:300", Data(picker));

        var offer = router.Handle("shut:300", Owner, AllRights(), true, "Owner");
        Assert.Contains("Confirm", offer.Text);

        var yes = Data(offer).Single(data => data.StartsWith("cmd:yes:", StringComparison.Ordinal));
        router.Handle(yes, Owner, AllRights(), true, "Owner");

        Assert.Contains("power:shutdown:300", host.Calls);
    }

    [Fact]
    public void View_only_people_cannot_open_power_or_shell()
    {
        var (router, _) = Build();

        var power = router.Handle("menu:powershutdown", Owner, ViewOnly(), false, "Viewer");
        Assert.Contains("do not have that right", power.Text);

        var shell = router.Handle("menu:shell", Owner, ViewOnly(), false, "Viewer");
        Assert.Contains("do not have that right", shell.Text);
    }

    [Fact]
    public void Quiet_hour_presets_apply_and_keep_the_screen_usable()
    {
        var (router, host) = Build();
        var screen = router.Handle("menu:dndhours", Owner, AllRights(), true, "Owner");
        Assert.Contains("menu:dndw1", Data(screen));

        var applied = router.Handle("menu:dndw2", Owner, AllRights(), true, "Owner");
        Assert.Contains("23:00", applied.Text);
        Assert.Contains("dndwindow:23:00-08:00", host.Calls);
    }

    [Fact]
    public void Test_alert_reports_whether_it_really_showed()
    {
        var (router, host) = Build();
        router.Handle("menu:alert", Owner, AllRights(), true, "Owner");
        Assert.True(host.AlertShown);
    }

    [Fact]
    public void Help_screen_and_command_list_are_reachable()
    {
        var (router, _) = Build();
        var help = router.Handle("menu:help", Owner, AllRights(), true, "Owner");
        Assert.Contains("menu:commands", Data(help));
        Assert.Contains("menu:history", Data(help));
        Assert.Contains("menu:updates", Data(help));

        var commands = router.Handle("menu:commands", Owner, AllRights(), true, "Owner");
        Assert.Contains("/status", commands.Text);
        Assert.Contains("/history", commands.Text);
    }

    [Fact]
    public void History_screen_shows_totals_and_recent_events()
    {
        var (router, _) = Build();
        var reply = router.Handle("menu:history", Owner, AllRights(), true, "Owner");

        Assert.Contains("Outage history", reply.Text);
        Assert.Contains("Outages: <b>2</b>", reply.Text);
        Assert.Contains("Total on battery", reply.Text);
        Assert.Contains("16A sensor", reply.Text);
        Assert.Contains("Power lost", reply.Text);
        Assert.Contains("menu:history", Data(reply));
    }

    [Fact]
    public void Updates_screen_offers_the_release_page_without_installing()
    {
        var (router, host) = Build();
        host.Updates = new UpdateResult
        {
            State = UpdateState.Available,
            CurrentVersion = host.Version,
            CheckedAt = DateTimeOffset.Now,
            Release = new ReleaseInfo
            {
                Tag = "v1.4.0",
                Name = "UPSGuard 1.4.0",
                Url = "https://github.com/Sankalp004/upsguard/releases/tag/v1.4.0",
                Notes = "Update checker and outage history.",
            },
        };

        var reply = router.Handle("menu:updates", Owner, AllRights(), true, "Owner");

        Assert.Contains("Installed", reply.Text);
        Assert.Contains("1.4.0 is available", reply.Text);
        var link = (reply.Buttons ?? Array.Empty<IReadOnlyList<TgButton>>())
            .SelectMany(row => row)
            .Single(button => button.Url is not null);
        Assert.Equal(UpdateChecker.ReleasesUrl, link.Url);

        router.Handle("menu:updcheck", Owner, AllRights(), true, "Owner");
        Assert.Contains("update-check", host.Calls);
    }
}
