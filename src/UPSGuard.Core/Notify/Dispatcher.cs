using System.Text;
using System.Text.Json;
using UPSGuard.Core.Config;
using UPSGuard.Core.Telegram;

namespace UPSGuard.Core.Notify;

/// <summary>
/// Delivers an alert to every configured channel, retries transient failures
/// and spools anything that could not be delivered so the next start can send
/// it. Delivery runs off the caller's thread unless <c>wait</c> is set.
/// </summary>
public sealed class Dispatcher
{
    private readonly List<INotifyChannel> _channels = new();
    private readonly Log _log;
    private readonly int _retries;
    private readonly TimeSpan _timeout;
    private readonly object _spoolLock = new();
    private readonly SemaphoreSlim _flushGate = new(1, 1);

    public Dispatcher(NotifyConfig notify, TelegramClient? telegram, Log log)
    {
        _log = log;
        _retries = Math.Max(1, notify.Retries);
        _timeout = TimeSpan.FromSeconds(notify.TimeoutSeconds > 0 ? notify.TimeoutSeconds : 8);

        var channels = notify.Channels;
        if (channels.Telegram.Enabled && telegram is not null)
            Add(new TelegramChannel(telegram, channels.Telegram));
        if (channels.Ntfy.Enabled)
            Add(new NtfyChannel(channels.Ntfy, _timeout));
        if (channels.Webhook.Enabled)
            Add(new WebhookChannel(channels.Webhook, _timeout));
        if (channels.Email.Enabled)
            Add(new EmailChannel(channels.Email, _timeout));
    }

    private void Add(INotifyChannel channel)
    {
        if (channel.Ready())
            _channels.Add(channel);
        else
            _log.Warn($"Channel {channel.Name} is enabled but not fully configured");
    }

    public bool HasChannels => _channels.Count > 0;

    public void Send(Alert alert, bool wait = false)
    {
        if (_channels.Count == 0)
            return;
        if (wait)
        {
            DeliverAllAsync(alert, CancellationToken.None).GetAwaiter().GetResult();
            return;
        }
        _ = Task.Run(() => DeliverAllAsync(alert, CancellationToken.None));
    }

    /// <summary>Best-effort delivery for a dying process (e.g. Windows session end).</summary>
    public async Task<bool> SendNowAsync(Alert alert, TimeSpan? budget = null)
    {
        if (_channels.Count == 0)
            return false;

        var deadline = DateTime.UtcNow + (budget ?? TimeSpan.FromSeconds(3));
        var delivered = false;
        foreach (var channel in _channels)
        {
            var entryId = Spool(alert, channel.Name);
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.FromSeconds(0.2))
            {
                _log.Warn($"No time left to send via {channel.Name} - queued for the next start");
                continue;
            }
            try
            {
                var ok = await channel.SendAsync(
                    alert, Min(left, TimeSpan.FromSeconds(2.5))).ConfigureAwait(false);
                if (!ok)
                    continue;
                if (entryId is not null)
                    Unspool(entryId);
                delivered = true;
            }
            catch (Exception ex)
            {
                _log.Warn($"Could not send via {channel.Name}: {ex.Message}");
            }
        }
        return delivered;
    }

    private async Task DeliverAllAsync(Alert alert, CancellationToken token)
    {
        foreach (var channel in _channels)
            await DeliverAsync(channel, alert, token).ConfigureAwait(false);
    }

    private async Task DeliverAsync(INotifyChannel channel, Alert alert, CancellationToken token)
    {
        for (var attempt = 1; attempt <= _retries; attempt++)
        {
            try
            {
                if (await channel.SendAsync(alert, null, token).ConfigureAwait(false))
                {
                    _log.Info($"Alert '{alert.Title}' delivered via {channel.Name}");
                    return;
                }
                _log.Warn($"Alert '{alert.Title}' was rejected by {channel.Name} (attempt {attempt})");
            }
            catch (Exception ex)
            {
                _log.Warn($"Alert '{alert.Title}' failed via {channel.Name}: {ex.Message}");
            }

            if (attempt == _retries)
                break;
            var delay = TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempt), 10));
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        Spool(alert, channel.Name);
        _log.Warn($"Alert '{alert.Title}' could not be delivered via {channel.Name} - queued");
    }

    public int PendingSpoolCount()
    {
        try
        {
            if (!File.Exists(AppPaths.OutboxFile))
                return 0;
            return File.ReadAllLines(AppPaths.OutboxFile)
                .Count(line => line.Trim().Length > 0);
        }
        catch (IOException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Send anything left in the outbox, prefixed so the delay is obvious. A
    /// one-at-a-time gate keeps the startup flush, the retry timer and a manual
    /// flush from sending the same entry twice.
    /// </summary>
    public async Task<int> FlushSpoolAsync(CancellationToken token = default)
    {
        if (_channels.Count == 0 || !File.Exists(AppPaths.OutboxFile))
            return 0;

        await _flushGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // The previous holder may have emptied the file while we waited.
            if (!File.Exists(AppPaths.OutboxFile))
                return 0;

            List<string> lines;
            lock (_spoolLock)
            {
                try
                {
                    lines = File.ReadAllLines(AppPaths.OutboxFile).ToList();
                }
                catch (IOException)
                {
                    return 0;
                }
            }

            var delivered = 0;
            var keep = new List<string>();
            foreach (var line in lines)
            {
                if (line.Trim().Length == 0)
                    continue;
                SpoolEntry? entry = null;
                try
                {
                    entry = JsonSerializer.Deserialize<SpoolEntry>(line);
                }
                catch (JsonException)
                {
                }
                if (entry is null)
                    continue;

                var channel = _channels.FirstOrDefault(c => c.Name == entry.Channel) ?? _channels[0];
                var alert = new Alert($"Late alert: {entry.Title}", entry.Message,
                    entry.Severity, entry.Event);
                try
                {
                    if (await channel.SendAsync(alert, null, token).ConfigureAwait(false))
                    {
                        delivered++;
                        continue;
                    }
                }
                catch (Exception ex)
                {
                    _log.Warn($"Late alert via {channel.Name} failed: {ex.Message}");
                }
                keep.Add(line);
            }

            lock (_spoolLock)
            {
                try
                {
                    if (keep.Count == 0)
                        File.Delete(AppPaths.OutboxFile);
                    else
                        File.WriteAllLines(AppPaths.OutboxFile, keep);
                }
                catch (IOException)
                {
                }
            }
            return delivered;
        }
        finally
        {
            _flushGate.Release();
        }
    }

    private string? Spool(Alert alert, string channel)
    {
        var entry = new SpoolEntry
        {
            Id = Guid.NewGuid().ToString("N")[..16],
            Channel = channel,
            Title = alert.Title,
            Message = alert.Message,
            Severity = alert.Severity,
            Event = alert.Event,
            QueuedAt = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
        };
        try
        {
            AppPaths.EnsureDirs();
            lock (_spoolLock)
            {
                File.AppendAllText(AppPaths.OutboxFile,
                    JsonSerializer.Serialize(entry) + Environment.NewLine, Encoding.UTF8);
            }
            return entry.Id;
        }
        catch (IOException ex)
        {
            _log.Warn($"Could not queue the alert: {ex.Message}");
            return null;
        }
    }

    private void Unspool(string id)
    {
        lock (_spoolLock)
        {
            try
            {
                if (!File.Exists(AppPaths.OutboxFile))
                    return;
                var keep = File.ReadAllLines(AppPaths.OutboxFile)
                    .Where(line =>
                    {
                        try
                        {
                            var entry = JsonSerializer.Deserialize<SpoolEntry>(line);
                            return entry is null || entry.Id != id;
                        }
                        catch (JsonException)
                        {
                            return false;
                        }
                    })
                    .ToList();
                if (keep.Count == 0)
                    File.Delete(AppPaths.OutboxFile);
                else
                    File.WriteAllLines(AppPaths.OutboxFile, keep);
            }
            catch (IOException)
            {
            }
        }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private sealed class SpoolEntry
    {
        [System.Text.Json.Serialization.JsonPropertyName("id")] public string Id { get; set; } = "";
        [System.Text.Json.Serialization.JsonPropertyName("channel")] public string Channel { get; set; } = "";
        [System.Text.Json.Serialization.JsonPropertyName("title")] public string Title { get; set; } = "";
        [System.Text.Json.Serialization.JsonPropertyName("message")] public string Message { get; set; } = "";
        [System.Text.Json.Serialization.JsonPropertyName("severity")] public string Severity { get; set; } = "warning";
        [System.Text.Json.Serialization.JsonPropertyName("event")] public string Event { get; set; } = "outage";
        [System.Text.Json.Serialization.JsonPropertyName("queued_at")] public string QueuedAt { get; set; } = "";
    }
}
