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
            _config = config;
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
        var hosts = plug.AllHosts().ToList();
        if (!string.IsNullOrEmpty(_resolvedPrimaryHost) &&
            !hosts.Contains(_resolvedPrimaryHost, StringComparer.OrdinalIgnoreCase))
            hosts.Add(_resolvedPrimaryHost);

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
                hosts.Add(moved);
                _log.Warn($"Sensor {wantedMac} moved to {moved}; following its MAC");
                group = await ProbeHostsAsync(hosts).ConfigureAwait(false);
            }
        }

        var lanDown = await LanDownAsync(token).ConfigureAwait(false);

        if (group.Reachable)
        {
            _failures = 0;
            _lanDownSince = DateTimeOffset.MinValue;
            TrackPartial(group, now);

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

    private async Task<bool> LanDownAsync(CancellationToken token)
    {
        var refs = _config.Detection.ReferenceHosts;
        if (refs.Count == 0)
            return false;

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
