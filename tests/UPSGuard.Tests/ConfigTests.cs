using System.Text.Json;
using UPSGuard.Core.Config;

namespace UPSGuard.Tests;

public class ConfigTests
{
    [Fact]
    public void Unknown_keys_survive_a_round_trip()
    {
        var path = Path.Combine(Path.GetTempPath(), $"upsguard-config-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """
        {
          "plug": { "host": "192.168.1.50", "ports": [80] },
          "detection": { "poll_interval_seconds": 5 },
          "custom_section": { "keep": "me" },
          "dry_run": false
        }
        """);

        var config = ConfigStore.Load(path);
        Assert.Equal("192.168.1.50", config.Plug.Host);
        Assert.True(config.Extra!.ContainsKey("custom_section"));

        ConfigStore.Save(config, path);
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal("me", document.RootElement
            .GetProperty("custom_section").GetProperty("keep").GetString());
    }

    [Fact]
    public void Normalise_clamps_dangerous_values()
    {
        var config = new AppConfig();
        config.Detection.PollIntervalSeconds = 0;
        config.Detection.FailureThreshold = 0;
        config.Plug.TimeoutSeconds = 99;

        ConfigStore.Normalise(config);

        Assert.True(config.Detection.PollIntervalSeconds >= 2);
        Assert.Equal(1, config.Detection.FailureThreshold);
        Assert.True(config.Plug.TimeoutSeconds <= 30);
    }

    [Fact]
    public void All_hosts_puts_the_primary_plug_first_and_drops_duplicates()
    {
        var plug = new PlugConfig
        {
            Host = "10.0.0.2",
            ExtraHosts = new List<string> { "10.0.0.3", "10.0.0.2", " " },
        };

        Assert.Equal(new[] { "10.0.0.2", "10.0.0.3" }, plug.AllHosts());
    }
}
