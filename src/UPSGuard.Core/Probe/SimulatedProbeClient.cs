namespace UPSGuard.Core.Probe;

/// <summary>
/// A probe that always reports the plug unreachable, used by
/// `--simulate-outage` to walk through the real detection/shutdown flow without
/// touching the network.
/// </summary>
public sealed class SimulatedProbeClient : IProbeClient
{
    public Task<ProbeResult> ProbeHostAsync(
        string host,
        IReadOnlyList<int> ports,
        double timeoutSeconds,
        bool pingEnabled,
        string? expectedMac = null,
        bool detailed = false,
        CancellationToken token = default) =>
        Task.FromResult(new ProbeResult
        {
            Host = host,
            Reachable = false,
            Note = "simulated outage",
        });

    public Task<GroupResult> ProbeGroupAsync(
        IReadOnlyList<string> hosts,
        IReadOnlyList<int> ports,
        double timeoutSeconds,
        bool pingEnabled,
        IReadOnlyDictionary<string, string>? macs = null,
        string? expectedMac = null,
        IReadOnlyDictionary<string, string>? labels = null,
        bool detailed = false,
        CancellationToken token = default)
    {
        var results = hosts
            .Select(host => new ProbeResult
            {
                Host = host,
                Reachable = false,
                Note = "simulated outage",
            })
            .ToArray();
        return Task.FromResult(new GroupResult
        {
            Results = results,
            Labels = labels ?? new Dictionary<string, string>(),
        });
    }
}
