using UPSGuard.Core.Config;
using UPSGuard.Core.Probe;

namespace UPSGuard.Core.Detection;

public enum MonitorState
{
    Unknown,
    Online,
    Partial,
    Offline,
    Paused,
}

public sealed record MonitorSnapshot
{
    public MonitorState State { get; init; } = MonitorState.Unknown;
    public GroupResult? LastGroup { get; init; }
    public int ConsecutiveFailures { get; init; }
    public DateTimeOffset LastPollUtc { get; init; }
    public string Detail { get; init; } = "";
}

public sealed class OutageEventArgs : EventArgs
{
    public required GroupResult Group { get; init; }
    public required string Reason { get; init; }
}

public sealed class RestoreEventArgs : EventArgs
{
    public required GroupResult Group { get; init; }
    public TimeSpan OutageDuration { get; init; }
}

/// <summary>
/// The watchdog state machine: poll the mains-powered devices, require several
/// consecutive failures, confirm with a recheck, and only then call it an
/// outage. A single plug dropping off Wi-Fi is never enough on its own.
/// </summary>
public sealed class Monitor
{
    private readonly IProbeClient _probe;
    private readonly Log _log;
    private readonly Func<string, CancellationToken, Task<string?>> _locateByMac;
    private readonly object _gate = new();

    private AppConfig _config;
    private int _failures;
    private DateTimeOffset _firstFailureUtc;
    private DateTimeOffset _outageStartedUtc;
    private readonly Dictionary<string, DateTimeOffset> _downSince = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _partialAlerted = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _lanDownSince = DateTimeOffset.MinValue;
    private bool _lanDownAnnounced;
    private string? _resolvedPrimaryHost;
    private DateTimeOffset _lastMacLookup = DateTimeOffset.MinValue;

    public Monitor(AppConfig config, Log log, IProbeClient? probe = null,
        Func<string, CancellationToken, Task<string?>>? locateByMac = null)
    {
        _config = config;
        _log = log;
        _probe = probe ?? new ProbeClient();
        _locateByMac = locateByMac ?? ((mac, token) =>
            new PlugLocator().FindHostByMacAsync(mac, token));
    }

    public MonitorSnapshot Snapshot { get; private set; } = new();

    public event EventHandler<OutageEventArgs>? OutageDetected;
    public event EventHandler<RestoreEventArgs>? PowerRestored;
    public event EventHandler<MonitorSnapshot>? SnapshotChanged;
    public event EventHandler<IReadOnlyList<string>>? PartialAlert;
    public event EventHandler? PollCompleted;
    public event EventHandler? CancelRequested;

    public void UpdateConfig(AppConfig config)
    {
        lock (_gate)
        {
            var old = _config.Plug;
            var hostChanged = !string.Equals(old.Host.Trim(), config.Plug.Host.Trim(),
                StringComparison.OrdinalIgnoreCase);
            var macChanged = !string.Equals(
                ProbeClient.NormaliseMac(old.Mac), ProbeClient.NormaliseMac(config.Plug.Mac),
                StringComparison.OrdinalIgnoreCase);
            _config = config;

            // The saved sensor changed (for example after "Scan network"): drop
            // the address learned for the previous MAC and the failure counters
            // that belonged to it, otherwise the monitor would keep probing the
            // old device and could declare an outage on the new one immediately.
            if (hostChanged || macChanged)
            {
                _resolvedPrimaryHost = null;
                _lastMacLookup = DateTimeOffset.MinValue;
                _failures = 0;
                _downSince.Clear();
                _partialAlerted.Clear();
                _lanDownSince = DateTimeOffset.MinValue;
                _lanDownAnnounced = false;
                _log.Info($"Sensor configuration changed - now watching " +
                          $"{config.Plug.Host.Trim()}" +
                          (ProbeClient.NormaliseMac(config.Plug.Mac) is { } mac
                              ? $" (MAC {mac})" : ""));
            }
        }
    }

    public async Task RunAsync(CancellationToken token)
    {
        var mac = ProbeClient.NormaliseMac(_config.Plug.Mac);
        var follow = mac is not null && _config.Plug.TrackByMac
            ? $" (following MAC {mac} across IP changes)"
            : "";
        _log.Info($"Monitor started: {string.Join(", ", _config.Plug.AllHosts())} " +
                  $"every {_config.Detection.PollIntervalSeconds:0.#}s{follow}");
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (File.Exists(AppPaths.CancelFile))
                {
                    try
                    {
                        File.Delete(AppPaths.CancelFile);
                    }
                    catch (IOException)
                    {
                    }
                    _log.Warn("Cancel requested from the command line or tray");
                    CancelRequested?.Invoke(this, EventArgs.Empty);
                }

                if (File.Exists(AppPaths.PausedFile))
                {
                    SetSnapshot(new MonitorSnapshot
                    {
                        State = MonitorState.Paused,
                        LastGroup = Snapshot.LastGroup,
                        ConsecutiveFailures = _failures,
                        LastPollUtc = Snapshot.LastPollUtc,
                        Detail = "monitoring paused",
                    });
                }
                else
                {
                    await PollOnceAsync(token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.Error("Poll failed", ex);
            }

            try
            {
                await Task.Delay(
                    TimeSpan.FromSeconds(_config.Detection.PollIntervalSeconds), token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        _log.Info("Monitor stopped");
    }

    public async Task PollOnceAsync(CancellationToken token)
    {
        var plug = _config.Plug;
        var detection = _config.Detection;
        // The configured address is only the first hint. Once the MAC has been
        // found at its current address, probe that address instead of both:
        // keeping the old IP in the group makes it show DOWN for ever and, with
        // a second sensor, raises a false "partial outage".
        var hosts = PrimaryHosts(plug);

        async Task<GroupResult> ProbeHostsAsync(IReadOnlyList<string> targets) =>
            await _probe.ProbeGroupAsync(
                targets, plug.Ports, plug.TimeoutSeconds, plug.PingEnabled,
                plug.Macs, plug.Mac, plug.Labels, token: token).ConfigureAwait(false);

        var group = await ProbeHostsAsync(hosts).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;

        // A DHCP change is not an outage. If the configured address stopped
        // answering, find the sensor by its MAC (rate limited) and probe that.
        if (!group.Reachable && plug.TrackByMac &&
            ProbeClient.NormaliseMac(plug.Mac) is { } wantedMac &&
            now - _lastMacLookup > TimeSpan.FromSeconds(45))
        {
            _lastMacLookup = now;
            var moved = await _locateByMac(wantedMac, token).ConfigureAwait(false);
            if (moved is not null &&
                !hosts.Contains(moved, StringComparer.OrdinalIgnoreCase))
            {
                _resolvedPrimaryHost = moved;
                hosts = PrimaryHosts(plug);
                _log.Warn($"Sensor {wantedMac} moved to {moved}; following its MAC");
                group = await ProbeHostsAsync(hosts).ConfigureAwait(false);
            }
        }

        // Only ask about the LAN when the sensor did not answer: a healthy poll
        // must not spend an extra probe or ping the router.
        var lanDown = !group.Reachable &&
                      await LanDownAsync(hosts, token).ConfigureAwait(false);

        if (group.Reachable)
        {
            var recovered = _failures;
            _failures = 0;
            if (_lanDownAnnounced)
            {
                var held = _lanDownSince == DateTimeOffset.MinValue
                    ? TimeSpan.Zero
                    : now - _lanDownSince;
                _log.Info($"Network is back after {held.TotalSeconds:0}s - short LAN drop, " +
                          "no outage");
                _lanDownAnnounced = false;
            }
            _lanDownSince = DateTimeOffset.MinValue;
            TrackPartial(group, now);
            if (recovered > 0 && Snapshot.State != MonitorState.Offline)
                _log.Info($"Sensor answered again after {recovered} failed check(s) - " +
                          "below the outage threshold, no action taken");

            if (Snapshot.State == MonitorState.Offline)
            {
                var duration = now - _outageStartedUtc;
                _log.Info($"Power restored after {duration.TotalSeconds:0}s");
                SetSnapshot(new MonitorSnapshot
                {
                    State = MonitorState.Online,
                    LastGroup = group,
                    LastPollUtc = now,
                    Detail = "power restored",
                });
                PowerRestored?.Invoke(this, new RestoreEventArgs
                {
                    Group = group,
                    OutageDuration = duration,
                });
            }
            else
            {
                SetSnapshot(new MonitorSnapshot
                {
                    State = MonitorState.Online,
                    LastGroup = group,
                    LastPollUtc = now,
                    Detail = group.Results.Count > 1 ? "all sensors reachable" : "sensor reachable",
                });
            }

            PollCompleted?.Invoke(this, EventArgs.Empty);
            return;
        }

        // Still in the same outage: keep the snapshot fresh but never re-fire
        // the outage event, or a long outage would reset its own countdown.
        if (Snapshot.State == MonitorState.Offline)
        {
            SetSnapshot(new MonitorSnapshot
            {
                State = MonitorState.Offline,
                LastGroup = group,
                ConsecutiveFailures = _failures,
                LastPollUtc = now,
                Detail = "power outage confirmed",
            });
            PollCompleted?.Invoke(this, EventArgs.Empty);
            return;
        }

        if (lanDown)
        {
            if (_lanDownSince == DateTimeOffset.MinValue)
                _lanDownSince = now;
            var policy = (_config.Detection.NetworkDownPolicy ?? "shutdown").Trim().ToLowerInvariant();
            if (!_lanDownAnnounced && policy != "ignore")
            {
                _lanDownAnnounced = true;
                var hold = Math.Max(0, _config.Detection.LanDownGraceSeconds);
                _log.Warn("Sensor unreachable and this PC's own network is down - " +
                          (hold > 0
                              ? $"holding the outage for {hold:0}s in case it is just a network drop"
                              : "no LAN grace configured, so it counts as an outage"));
            }
            if (policy == "ignore")
            {
                _log.Warn("Plug unreachable and the LAN is down - network_down_policy=ignore, " +
                          "not treating this as a power outage");
                SetSnapshot(new MonitorSnapshot
                {
                    State = MonitorState.Partial,
                    LastGroup = group,
                    LastPollUtc = now,
                    Detail = "network down (ignored)",
                });
                PollCompleted?.Invoke(this, EventArgs.Empty);
                return;
            }

            var grace = TimeSpan.FromSeconds(_config.Detection.LanDownGraceSeconds);
            if (now - _lanDownSince < grace)
            {
                SetSnapshot(new MonitorSnapshot
                {
                    State = MonitorState.Partial,
                    LastGroup = group,
                    LastPollUtc = now,
                    Detail = $"LAN down, waiting {grace.TotalSeconds:0}s grace",
                });
                PollCompleted?.Invoke(this, EventArgs.Empty);
                return;
            }
        }

        if (_failures == 0)
            _firstFailureUtc = now;
        _failures++;
        _log.Warn($"Probe failed ({_failures}/{_config.Detection.FailureThreshold}): " +
                  string.Join("; ", group.Results.Select(r => $"{group.NameFor(r)} {r.Describe()}")));

        if (_failures < _config.Detection.FailureThreshold)
        {
            SetSnapshot(new MonitorSnapshot
            {
                State = MonitorState.Online,
                LastGroup = group,
                ConsecutiveFailures = _failures,
                LastPollUtc = now,
                Detail = $"failure {_failures}/{_config.Detection.FailureThreshold}",
            });
            PollCompleted?.Invoke(this, EventArgs.Empty);
            return;
        }

        // Threshold reached: wait the confirm window, then re-probe once. A
        // router reboot or a momentary blip must not start a shutdown timer.
        var wait = TimeSpan.FromSeconds(_config.Detection.ConfirmRecheckSeconds);
        if (wait > TimeSpan.Zero)
        {
            _log.Info($"Threshold reached - confirming in {wait.TotalSeconds:0.#}s");
            await Task.Delay(wait, token).ConfigureAwait(false);
            group = await ProbeHostsAsync(hosts).ConfigureAwait(false);
        }

        if (group.Reachable)
        {
            _failures = 0;
            _log.Info("Confirm recheck saw the device again - no outage");
            SetSnapshot(new MonitorSnapshot
            {
                State = MonitorState.Online,
                LastGroup = group,
                LastPollUtc = DateTimeOffset.UtcNow,
                Detail = "confirmed reachable",
            });
            PollCompleted?.Invoke(this, EventArgs.Empty);
            return;
        }

        _outageStartedUtc = _firstFailureUtc;
        _log.Warn("Power outage confirmed");
        SetSnapshot(new MonitorSnapshot
        {
            State = MonitorState.Offline,
            LastGroup = group,
            ConsecutiveFailures = _failures,
            LastPollUtc = DateTimeOffset.UtcNow,
            Detail = "power outage confirmed",
        });
        OutageDetected?.Invoke(this, new OutageEventArgs
        {
            Group = group,
            Reason = lanDown ? "LAN and sensor unreachable" : "sensor unreachable",
        });
        PollCompleted?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The address list for one poll: the MAC-resolved primary address once it
    /// is known (never the stale configured IP at the same time), then any extra
    /// sensors the user added.
    /// </summary>
    private List<string> PrimaryHosts(PlugConfig plug)
    {
        var hosts = new List<string>();
        var primary = !string.IsNullOrEmpty(_resolvedPrimaryHost)
            ? _resolvedPrimaryHost
            : plug.Host.Trim();
        if (primary.Length > 0)
            hosts.Add(primary);

        foreach (var extra in plug.ExtraHosts)
        {
            var trimmed = (extra ?? "").Trim();
            if (trimmed.Length > 0 &&
                !hosts.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                hosts.Add(trimmed);
        }
        return hosts;
    }

    /// <summary>
    /// True when the failure is about the network rather than the mains.
    ///
    /// Explicit reference devices win. Without them the PC's own link is used:
    /// if no interface still sits in the sensor's subnet, or the router cannot
    /// be reached, the link is down - which is what a dropped Wi-Fi session
    /// looks like. Treating that as a mains outage used to send POWER LOST
    /// while the power was fine.
    /// </summary>
    private async Task<bool> LanDownAsync(IReadOnlyList<string> hosts, CancellationToken token)
    {
        IReadOnlyList<string> refs = _config.Detection.ReferenceHosts;
        if (refs.Count == 0)
        {
            // Without configured references, ask the PC itself. No default
            // gateway at all means this machine has no usable link, so the
            // sensor's silence is not evidence of a mains outage.
            refs = LocalNetwork.Gateways();
            if (refs.Count == 0)
            {
                var sensor = hosts.Count > 0 ? hosts[0] : "";
                return !LocalNetwork.HasAddressInSubnet(sensor);
            }
        }

        var results = await Task.WhenAll(refs.Select(host =>
            _probe.ProbeHostAsync(host, new[] { 80, 443 }, 1.0, true, token: token)))
            .ConfigureAwait(false);
        return results.All(r => !r.Reachable);
    }

    private void TrackPartial(GroupResult group, DateTimeOffset now)
    {
        if (group.Results.Count < 2)
            return;

        var down = group.Results.Where(r => !r.Reachable).ToList();
        foreach (var result in down)
        {
            if (!_downSince.ContainsKey(result.Host))
                _downSince[result.Host] = now;
        }
        foreach (var host in _downSince.Keys.ToList())
        {
            if (group.Results.Any(r => r.Host == host && r.Reachable))
            {
                _downSince.Remove(host);
                _partialAlerted.Remove(host);
            }
        }

        var window = TimeSpan.FromSeconds(_config.Detection.PartialAlertSeconds);
        if (window <= TimeSpan.Zero)
            return;

        var ripe = down
            .Where(r => now - _downSince.GetValueOrDefault(r.Host, now) >= window)
            .Where(r => !_partialAlerted.Contains(r.Host))
            .ToList();
        if (ripe.Count == 0)
            return;

        foreach (var result in ripe)
            _partialAlerted.Add(result.Host);
        var names = ripe.Select(group.NameFor).ToList();
        _log.Warn($"Partial outage: {string.Join(", ", names)} unreachable " +
                  $"for over {window.TotalMinutes:0.#} min");
        PartialAlert?.Invoke(this, names);
    }

    private void SetSnapshot(MonitorSnapshot snapshot)
    {
        Snapshot = snapshot;
        SnapshotChanged?.Invoke(this, snapshot);
    }
}
