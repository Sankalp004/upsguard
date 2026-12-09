using UPSGuard.Core;
using UPSGuard.Core.Config;
using UPSGuard.Core.Detection;
using UPSGuard.Core.Probe;

namespace UPSGuard.Tests;

public class MonitorTests
{
    private sealed class FakeProbe : IProbeClient
    {
        public bool Reachable { get; set; } = true;
        public bool NetworkUp { get; set; } = true;
        public string? ReachableHost { get; set; }
        public int GroupCalls { get; private set; }

        public Task<ProbeResult> ProbeHostAsync(
            string host, IReadOnlyList<int> ports, double timeoutSeconds, bool pingEnabled,
            string? expectedMac = null, bool detailed = false, CancellationToken token = default) =>
            Task.FromResult(new ProbeResult { Host = host, Reachable = NetworkUp });

        public Task<GroupResult> ProbeGroupAsync(
            IReadOnlyList<string> hosts, IReadOnlyList<int> ports, double timeoutSeconds,
            bool pingEnabled, IReadOnlyDictionary<string, string>? macs = null,
            string? expectedMac = null, IReadOnlyDictionary<string, string>? labels = null,
            bool detailed = false, CancellationToken token = default)
        {
            GroupCalls++;
            var results = hosts.Select(host => new ProbeResult
            {
                Host = host,
                Reachable = ReachableHost is not null
                    ? string.Equals(host, ReachableHost, StringComparison.OrdinalIgnoreCase)
                    : Reachable,
                OpenPorts = new[] { 80 },
            }).ToArray();
            return Task.FromResult(new GroupResult
            {
                Results = results,
                Labels = labels ?? new Dictionary<string, string>(),
            });
        }
    }

    private static (UPSGuard.Core.Detection.Monitor monitor, FakeProbe probe) Build(
        int threshold = 3,
        Action<AppConfig>? configure = null,
        Func<string, CancellationToken, Task<string?>>? locateByMac = null)
    {
        var config = new AppConfig();
        config.Plug.Host = "10.0.0.2";
        config.Detection.FailureThreshold = threshold;
        config.Detection.ConfirmRecheckSeconds = 0;
        config.Detection.ReferenceHosts.Clear();
        configure?.Invoke(config);

        var log = new Log(Path.Combine(Path.GetTempPath(), $"upsguard-test-{Guid.NewGuid():N}.log"))
        {
            Minimum = LogLevel.Error,
        };
        var probe = new FakeProbe();
        return (new UPSGuard.Core.Detection.Monitor(config, log, probe, locateByMac), probe);
    }

    [Fact]
    public async Task A_dropped_pc_link_is_not_a_mains_outage()
    {
        var (monitor, probe) = Build();
        var outages = 0;
        monitor.OutageDetected += (_, _) => outages++;

        // The PC's own Wi-Fi dropped: the sensor is unreachable, but so is the
        // router. The sensor's silence proves nothing about the mains.
        probe.Reachable = false;
        probe.NetworkUp = false;
        for (var i = 0; i < 5; i++)
            await monitor.PollOnceAsync(CancellationToken.None);

        Assert.Equal(0, outages);
        Assert.Equal(MonitorState.Partial, monitor.Snapshot.State);
        Assert.Contains("LAN down", monitor.Snapshot.Detail);

        probe.Reachable = true;
        probe.NetworkUp = true;
        await monitor.PollOnceAsync(CancellationToken.None);
        Assert.Equal(MonitorState.Online, monitor.Snapshot.State);
    }

    [Fact]
    public async Task One_failure_below_the_threshold_is_not_an_outage()
    {
        var (monitor, probe) = Build();
        var outages = 0;
        monitor.OutageDetected += (_, _) => outages++;

        probe.Reachable = false;
        await monitor.PollOnceAsync(CancellationToken.None);

        Assert.Equal(0, outages);
        Assert.Equal(MonitorState.Online, monitor.Snapshot.State);
    }

    [Fact]
    public async Task Consecutive_failures_reach_the_threshold_and_declare_an_outage()
    {
        var (monitor, probe) = Build(threshold: 3);
        var outages = 0;
        monitor.OutageDetected += (_, _) => outages++;

        probe.Reachable = false;
        for (var i = 0; i < 3; i++)
            await monitor.PollOnceAsync(CancellationToken.None);

        Assert.Equal(1, outages);
        Assert.Equal(MonitorState.Offline, monitor.Snapshot.State);
    }

    [Fact]
    public async Task A_reachable_recheck_cancels_the_outage()
    {
        var (monitor, probe) = Build(threshold: 2);
        var outages = 0;
        monitor.OutageDetected += (_, _) => outages++;

        probe.Reachable = false;
        await monitor.PollOnceAsync(CancellationToken.None);
        // The confirm recheck sees the device again, so no outage is declared.
        probe.Reachable = true;
        await monitor.PollOnceAsync(CancellationToken.None);

        Assert.Equal(0, outages);
        Assert.Equal(MonitorState.Online, monitor.Snapshot.State);
    }

    [Fact]
    public async Task A_persistent_outage_fires_only_once()
    {
        var (monitor, probe) = Build(threshold: 1);
        var outages = 0;
        monitor.OutageDetected += (_, _) => outages++;

        probe.Reachable = false;
        for (var i = 0; i < 5; i++)
            await monitor.PollOnceAsync(CancellationToken.None);

        Assert.Equal(1, outages);
        Assert.Equal(MonitorState.Offline, monitor.Snapshot.State);
    }

    [Fact]
    public async Task Restore_after_an_outage_raises_power_restored()
    {
        var (monitor, probe) = Build(threshold: 1);
        var restored = 0;
        monitor.PowerRestored += (_, _) => restored++;

        probe.Reachable = false;
        await monitor.PollOnceAsync(CancellationToken.None);
        probe.Reachable = true;
        await monitor.PollOnceAsync(CancellationToken.None);

        Assert.Equal(1, restored);
        Assert.Equal(MonitorState.Online, monitor.Snapshot.State);
    }

    [Fact]
    public async Task A_short_blip_below_the_threshold_recovers_without_an_outage()
    {
        var (monitor, probe) = Build(threshold: 3);
        var outages = 0;
        monitor.OutageDetected += (_, _) => outages++;

        probe.Reachable = false;
        await monitor.PollOnceAsync(CancellationToken.None);
        await monitor.PollOnceAsync(CancellationToken.None);
        Assert.Equal(2, monitor.Snapshot.ConsecutiveFailures);

        probe.Reachable = true;
        await monitor.PollOnceAsync(CancellationToken.None);

        Assert.Equal(0, outages);
        Assert.Equal(0, monitor.Snapshot.ConsecutiveFailures);
        Assert.Equal(MonitorState.Online, monitor.Snapshot.State);
    }

    [Fact]
    public async Task The_old_address_is_dropped_after_the_mac_is_found_elsewhere()
    {
        var (monitor, probe) = Build(
            threshold: 1,
            configure: config =>
            {
                config.Plug.Mac = "d4:d6:df:bf:45:6b";
                config.Plug.TrackByMac = true;
            },
            locateByMac: (_, _) => Task.FromResult<string?>("10.0.0.9"));

        // Only the moved address answers; the stale configured IP stays down.
        probe.ReachableHost = "10.0.0.9";
        await monitor.PollOnceAsync(CancellationToken.None);

        var group = monitor.Snapshot.LastGroup!;
        Assert.Single(group.Results);
        Assert.Equal("10.0.0.9", group.Results[0].Host);
        Assert.DoesNotContain(group.Results, result => result.Host == "10.0.0.2");
    }

    [Fact]
    public async Task Choosing_a_new_sensor_clears_the_address_learned_for_the_old_one()
    {
        var (monitor, probe) = Build(
            threshold: 1,
            configure: config =>
            {
                config.Plug.Mac = "d4:d6:df:bf:45:6b";
                config.Plug.TrackByMac = true;
            },
            locateByMac: (_, _) => Task.FromResult<string?>("10.0.0.9"));

        probe.ReachableHost = "10.0.0.9";
        await monitor.PollOnceAsync(CancellationToken.None);
        Assert.Equal("10.0.0.9", monitor.Snapshot.LastGroup!.Results[0].Host);

        // The user picks another device in the radar: host/MAC both change.
        var config = new AppConfig();
        config.Plug.Host = "10.0.0.20";
        config.Plug.Mac = "60:15:6f:28:36:3f";
        config.Plug.TrackByMac = true;
        config.Detection.FailureThreshold = 1;
        config.Detection.ConfirmRecheckSeconds = 0;
        monitor.UpdateConfig(config);

        probe.ReachableHost = "10.0.0.20";
        await monitor.PollOnceAsync(CancellationToken.None);

        Assert.Equal("10.0.0.20", monitor.Snapshot.LastGroup!.Results[0].Host);
        Assert.Equal(MonitorState.Online, monitor.Snapshot.State);
    }
}
