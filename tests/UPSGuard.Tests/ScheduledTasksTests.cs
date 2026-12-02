using System.Xml.Linq;
using UPSGuard.Core.Boot;

namespace UPSGuard.Tests;

public class ScheduledTasksTests
{
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    [Fact]
    public void Boot_task_runs_boot_check_as_system()
    {
        var xml = XDocument.Parse(ScheduledTasks.BuildTaskXml(
            @"C:\Program Files\UPSGuard\UPSGuard.exe", @"C:\Users\A\AppData\Local\UPSGuard", @"C:\Program Files\UPSGuard"));

        var exec = xml.Descendants(Ns + "Exec").Single();
        Assert.Equal(@"C:\Program Files\UPSGuard\UPSGuard.exe", exec.Element(Ns + "Command")!.Value);
        Assert.Contains("--boot-check", exec.Element(Ns + "Arguments")!.Value);
        Assert.Equal("S-1-5-18", xml.Descendants(Ns + "UserId").Single().Value);
        Assert.NotNull(xml.Descendants(Ns + "BootTrigger").SingleOrDefault());
    }

    [Fact]
    public void Watchdog_task_repeats_every_five_minutes()
    {
        var xml = XDocument.Parse(ScheduledTasks.BuildWatchdogXml(
            @"C:\UPSGuard\UPSGuard.exe", @"C:\Data", @"C:\UPSGuard"));

        Assert.Equal("PT5M",
            xml.Descendants(Ns + "Repetition").Single().Element(Ns + "Interval")!.Value);
        Assert.Contains("--watchdog", xml.Descendants(Ns + "Arguments").Single().Value);
        Assert.NotNull(xml.Descendants(Ns + "TimeTrigger").SingleOrDefault());
    }

    [Fact]
    public void Path_and_data_folder_are_escaped()
    {
        var xml = XDocument.Parse(ScheduledTasks.BuildTaskXml(
            @"C:\A&B\UPSGuard.exe", @"C:\Data & More", @"C:\A&B"));

        var exec = xml.Descendants(Ns + "Exec").Single();
        Assert.Equal(@"C:\A&B\UPSGuard.exe", exec.Element(Ns + "Command")!.Value);
        Assert.Contains(@"C:\Data & More", exec.Element(Ns + "Arguments")!.Value);
        Assert.Contains("&quot;", ScheduledTasks.BuildTaskXml(
            @"C:\A&B\UPSGuard.exe", @"C:\Data & More", @"C:\A&B"));
    }
}
