using UPSGuard.Core;
using UPSGuard.Core.Config;
using UPSGuard.Core.Detection;
using UPSGuard.Core.Telegram;

namespace UPSGuard.Tests;

/// <summary>In-memory IBotHost used to exercise the command router without a PC.</summary>
internal sealed class FakeBotHost : IBotHost
{
    public string Version => "1.3.0-test";
    public string HostName => "TEST-PC";
    public MonitorSnapshot Snapshot { get; } = new()
    {
        State = UPSGuard.Core.Detection.MonitorState.Online,
    };
    public bool MonitoringPaused { get; private set; }
    public bool TimerEnabled { get; private set; } = true;
    public bool DryRun => false;
    public bool ReadOnlyExec { get; private set; }
    public bool IsElevated => true;
    public DateTimeOffset? ShutdownAt => null;
    public DateTimeOffset? StartedAt { get; } = DateTimeOffset.Now.AddMinutes(-5);
    public double ShutdownDelaySeconds { get; private set; } = 600;
    public string MonitorState => "online";
    public DndConfig Dnd { get; } = new();
    public TelegramConfig Telegram { get; } = new() { OwnerId = "42" };
    public string LastExitText => "manual restart";
    public int PendingAlerts => 0;

    public List<string> Calls { get; } = new();
    public bool AlertShown { get; private set; }
    public string? RenamedTo { get; private set; }

    public void SaveConfig() => Calls.Add("save");
    public IReadOnlyList<PlugEntry> PlugEntries() => new[]
    {
        new PlugEntry(1, "192.168.1.3", "16A sensor", "d4:d6:df:bf:45:6b"),
    };

    public string CheckNow()
    {
        Calls.Add("check");
        return "1 sensor checked: up";
    }

    public void RequestCancel(string reason) => Calls.Add($"cancel:{reason}");
    public void RequestPause()
    {
        MonitoringPaused = true;
        Calls.Add("pause");
    }

    public void RequestResume()
    {
        MonitoringPaused = false;
        Calls.Add("resume");
    }

    public void SetTimer(bool enabled)
    {
        TimerEnabled = enabled;
        Calls.Add($"timer:{enabled}");
    }

    public void SetDelay(double seconds)
    {
        ShutdownDelaySeconds = seconds;
        Calls.Add($"delay:{seconds}");
    }

    public void SetReadOnly(bool enabled) => ReadOnlyExec = enabled;

    public string RenamePlug(string selector, string name)
    {
        RenamedTo = name;
        return $"Sensor {selector} is now called {name}.";
    }

    public string AudioList() =>
        "<b>Audio output</b>\nCurrent: Speakers (Realtek)";
    public string AudioSwitch(string token)
    {
        Calls.Add($"audio:{token}");
        return $"<b>Audio output</b>\nSwitched to {token}.";
    }

    public IReadOnlyList<string> AudioDeviceLabels() =>
        new[] { "Speakers (Realtek)", "Steam Streaming Speakers" };

    public string SessionsText() =>
        "<b>Terminal sessions</b>\n• Console - id 1, Active, console, user ADMIN";
    public string DisconnectRdp()
    {
        Calls.Add("disconnect-rdp");
        return "Disconnected 1 RDP session.";
    }

    public string RepairStreams()
    {
        Calls.Add("repair-streams");
        return "Stream helpers repaired.";
    }

    public string MuteAlarm(double minutes, string mode)
    {
        Calls.Add($"mute:{minutes}:{mode}");
        return "Alarm silenced.";
    }

    public string UnmuteAlarm()
    {
        Calls.Add("unmute");
        return "Alarm back on.";
    }

    public string SetDndSchedule(bool enabled)
    {
        Dnd.Enabled = enabled;
        Calls.Add($"dndschedule:{enabled}");
        return enabled ? "Quiet hours on." : "Quiet hours off.";
    }

    public string SetDndWindow(string start, string end)
    {
        Dnd.Start = start;
        Dnd.End = end;
        Calls.Add($"dndwindow:{start}-{end}");
        return $"Quiet hours set to {start}-{end}.";
    }

    public string SetDndMode(string mode)
    {
        Dnd.Mode = mode;
        return $"Mode is {mode}.";
    }

    public string SetDndKeep(bool keep)
    {
        Dnd.KeepCritical = keep;
        return keep ? "Beep on outage on." : "Beep on outage off.";
    }

    public bool ShowTestAlert(int seconds)
    {
        AlertShown = true;
        return true;
    }

    public string PowerAction(string action, int seconds)
    {
        Calls.Add($"power:{action}:{seconds}");
        return $"{action} scheduled.";
    }

    public string RemoteCancel()
    {
        Calls.Add("remote-cancel");
        return "Countdown cancelled.";
    }

    public string ExecCommand(string command)
    {
        Calls.Add($"exec:{command}");
        return command;
    }
}
