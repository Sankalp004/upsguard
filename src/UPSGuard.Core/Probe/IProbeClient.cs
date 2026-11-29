namespace UPSGuard.Core.Probe;

/// <summary>Probe surface the detector depends on, so tests can fake it.</summary>
public interface IProbeClient
{
    Task<ProbeResult> ProbeHostAsync(
        string host,
        IReadOnlyList<int> ports,
        double timeoutSeconds,
        bool pingEnabled,
        string? expectedMac = null,
        bool detailed = false,
        CancellationToken token = default);

    Task<GroupResult> ProbeGroupAsync(
        IReadOnlyList<string> hosts,
        IReadOnlyList<int> ports,
        double timeoutSeconds,
        bool pingEnabled,
        IReadOnlyDictionary<string, string>? macs = null,
        string? expectedMac = null,
        IReadOnlyDictionary<string, string>? labels = null,
        bool detailed = false,
        CancellationToken token = default);
}
