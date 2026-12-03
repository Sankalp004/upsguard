using UPSGuard.Core.Config;
using UPSGuard.Core.Detection;
using UPSGuard.Core.History;
using UPSGuard.Core.Updates;

namespace UPSGuard.Core.Telegram;

/// <summary>One monitored device, as shown by /plugs and /name.</summary>
public sealed record PlugEntry(int Number, string Host, string Label, string Mac)
{
    public string DisplayName => Label.Length > 0 ? Label : "unnamed";
}

/// <summary>
/// Everything the bot needs from the running app. Kept free of UI types so the
/// command logic can be tested on its own.
/// </summary>
public interface IBotHost
{
    string Version { get; }
    string HostName { get; }
    MonitorSnapshot Snapshot { get; }
    bool MonitoringPaused { get; }
    bool TimerEnabled { get; }
    bool DryRun { get; }
    bool ReadOnlyExec { get; }
    bool IsElevated { get; }
    DateTimeOffset? ShutdownAt { get; }
    DateTimeOffset? StartedAt { get; }
    double ShutdownDelaySeconds { get; }
    string MonitorState { get; }
    DndConfig Dnd { get; }
    TelegramConfig Telegram { get; }
    string LastExitText { get; }
    int PendingAlerts { get; }
    HistorySummary History { get; }
    UpdateResult Updates { get; }
    bool UpdateCheckRunning { get; }

    void SaveConfig();
    IReadOnlyList<PlugEntry> PlugEntries();
    string CheckNow();
    void RequestCancel(string reason);
    void RequestPause();
    void RequestResume();
    void SetTimer(bool enabled);
    void SetDelay(double seconds);
    void SetReadOnly(bool enabled);
    string RenamePlug(string selector, string name);
    string AudioList();
    string AudioSwitch(string token);
    IReadOnlyList<string> AudioDeviceLabels();
    string SessionsText();
    string DisconnectRdp();
    string RepairStreams();
    string MuteAlarm(double minutes, string mode);
    string UnmuteAlarm();
    string SetDndSchedule(bool enabled);
    string SetDndWindow(string start, string end);
    string SetDndMode(string mode);
    string SetDndKeep(bool keep);
    bool ShowTestAlert(int seconds);
    string PowerAction(string action, int seconds);
    string RemoteCancel();
    string ExecCommand(string command);
    void RequestUpdateCheck();
}
