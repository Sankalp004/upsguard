namespace UPSGuard.Core.Lifecycle;

/// <summary>
/// Plain-text release notes sent once when the running version changes, matching
/// the Python build's changelog. Add a new entry here when AppPaths.AppVersion
/// changes.
/// </summary>
public static class Changelog
{
    private static readonly Dictionary<string, string[]> Releases = new(StringComparer.Ordinal)
    {
        ["1.5.4"] = new[]
        {
            "\"UPSGuard is running\" is now sent once per boot. A second start in the " +
            "same boot - a task re-run, a watchdog restart or a second update reboot - " +
            "stays quiet instead of sending another message.",
            "A run that dies seconds after boot is described as a restart, not a " +
            "\"NO CLEAN SHUTDOWN - power loss or crash\".",
            "A dropped Wi-Fi or network link on this PC is no longer reported as a " +
            "power outage. While this PC has no route to the router, the sensor's silence " +
            "proves nothing about the mains: the window shows \"Network problem\" and the " +
            "outage is held for the configured LAN grace instead of starting a countdown.",
            "The log now says when a failed sensor check is really a dropped network link, " +
            "and when that link comes back.",
        },
        ["1.5.3"] = new[]
        {
            "The Scan network button now sits on the sensor's address row, right where " +
            "you choose which device to watch, instead of in a separate section further " +
            "down the Sensors tab.",
        },
        ["1.5.2"] = new[]
        {
            "A short sensor drop is now visible even when it is too brief to be an " +
            "outage: the banner turns amber with \"Sensor not answering (1/3)\" and " +
            "the log records the failed check and the recovery. A 10-20 second cut " +
            "still will not shut the PC down - three failed checks plus the recheck " +
            "are required.",
            "New \"Check now\" button in the main window: probe the sensor immediately " +
            "and see ONLINE or DOWN with the result held on screen for 20 seconds.",
            "The Sensors tab and radar now explain how to test a smart plug: cut power " +
            "to the plug itself, not switch it off in its app (the plug stays online " +
            "then, so it cannot detect a mains loss).",
        },
        ["1.5.1"] = new[]
        {
            "The network radar's columns now fit the window, so the \"tracked\" note " +
            "and the device's reply are readable without scrolling sideways.",
            "The radar puts the cursor on the sensor UPSGuard is already watching, so " +
            "it is obvious which row would change if you pressed Track this device.",
        },
        ["1.5.0"] = new[]
        {
            "New network radar: Settings > Sensors > Scan network lists every device " +
            "that answers, with its address, the DNS name the router knows, its " +
            "hardware address and what it reports. Pick the sensor instead of typing " +
            "an IP and guessing which plug it is.",
            "The monitored device now shows the router's DNS name next to its IP, so " +
            "you can see at a glance whether UPSGuard watches the plug you meant " +
            "(for example P110 rather than P116M).",
            "Fixed a false DOWN row and a false \"partial outage\" after DHCP moved a " +
            "sensor: once its MAC is found at the new address, only that address is " +
            "probed, not the old IP as well for ever.",
            "Alerts queued while the network or Telegram was unreachable are retried " +
            "every 45 seconds, not just once at startup. A message queued at boot " +
            "during an outage is delivered when the connection returns.",
            "The \"Open config file\" shortcut is gone from the window, tray and " +
            "Settings. Editing the raw JSON by hand could silently break monitoring; " +
            "the Settings window now covers every option.",
        },
        ["1.4.1"] = new[]
        {
            "Fixed the doubled \"UPSGuard is running\" notification: when the " +
            "tray app takes over from the pre-sign-in boot monitor, it no longer " +
            "announces a second time at sign-in - you now get exactly one boot " +
            "notification.",
            "\"Running since\" and the /last uptime now count from boot instead " +
            "of from sign-in when the boot monitor is running, because monitoring " +
            "has been continuous since boot.",
        },
        ["1.4.0"] = new[]
        {
            "New outage journal: every outage, restore, cancellation and power " +
            "action is appended to runtime\\history.jsonl. /history and --history " +
            "show the outage count, total and longest time on battery, this run's " +
            "uptime and the latest events.",
            "New update check: about once a day UPSGuard compares its version with " +
            "the latest GitHub release. It never downloads or installs anything - " +
            "the tray, Settings, /update and --update-check show the result and " +
            "offer the release page.",
            "New diagnostics bundle: Settings > General > Support (or " +
            "--diagnostics) writes a ZIP with a summary, a live sensor probe, the " +
            "log tail and state files. Bot tokens, passwords, webhook URLs, chat " +
            "ids and MAC addresses are masked, so it can be attached to a public " +
            "GitHub issue.",
            "History and the last update result survive restarts. The config.json " +
            "schema and every existing setting are unchanged.",
        },
        ["1.3.0"] = new[]
        {
            "UPSGuard is now a native C# / .NET 8 app: one signed-in tray app " +
            "plus the same SYSTEM boot and watchdog tasks. No Python, PowerShell " +
            "or helper scripts are shipped or run.",
            "Everything you used before is still here: outage detection with MAC " +
            "identity, the countdown and Cancel, Telegram/ntfy/webhook/email " +
            "alerts, /run, /audio, sessions and RDP/stream repair.",
            "The config.json schema is unchanged. Copy your old config.json into " +
            "%LOCALAPPDATA%\\UPSGuard if you want to keep your settings after a " +
            "clean uninstall of the Python build.",
            "Uninstall still removes the tasks, the Run key and the data folder.",
        },
        ["1.2.3"] = new[]
        {
            "New /audio command for streaming hosts: after a killed Steam Remote " +
            "Play stream leaves the PC silent on its virtual speakers, list the " +
            "playback devices and switch the default from Telegram.",
            "/audio N switches one device for Console, Multimedia and " +
            "Communications; /audio local picks the first real speaker and " +
            "/audio stream goes back to Steam Streaming Speakers. A menu tile and " +
            "an 'audio' right (included in operator and poweruser) control access.",
            "It uses the Windows Core Audio API directly - no PowerShell helper and " +
            "no background audio watcher. The switch only happens when you ask.",
        },
        ["1.2.2"] = new[]
        {
            "Fixed the recurring \"schtasks.exe - Application Error (0xc0000142)\" " +
            "popup: the tray menu asked Windows about four scheduled tasks every two " +
            "seconds; it now uses a cached snapshot refreshed quietly in the background.",
            "UPSGuard now suppresses Windows loader error boxes for its helper " +
            "processes, so a failed ping or task check can no longer interrupt what " +
            "you are doing.",
        },
        ["1.2.1"] = new[]
        {
            "Fixed the sign-in handover: the tray now reliably sees and stops the " +
            "pre-login monitor, so two watchers can no longer run at once.",
            "Windows process checks no longer use os.kill (signal 0 is Ctrl+C " +
            "there, which made live processes look dead).",
            "Installing or removing the boot task clears a leftover SYSTEM monitor " +
            "from an older build.",
        },
        ["1.2.0"] = new[]
        {
            "Per-user Telegram rights: the owner decides who can view, alarm, " +
            "power, run commands and more. Manage them with /users.",
            "Watches the plug before sign-in (UPSGuard-Boot) and hands over to the " +
            "tray app at login, so an outage at the login screen still counts.",
            "Uninstall now removes every scheduled task, the Run key and the data " +
            "folder; tools\\verify_cleanup.ps1 checks for leftovers.",
            "Fixes: nested rights lists, delay buttons treated as minutes, and the " +
            "power preset/right name collision.",
        },
    };

    public static IReadOnlyList<string> Notes(string version) =>
        Releases.TryGetValue(version, out var notes) ? notes : Array.Empty<string>();

    /// <summary>A compact plain-text block, or an empty string when nothing is known.</summary>
    public static string Text(string version)
    {
        var notes = Notes(version);
        return notes.Count == 0 ? "" : string.Join("\n", notes.Select(line => $"- {line}"));
    }

    /// <summary>
    /// Notes for this build only when the last recorded run was a different
    /// version. Records the running version as a side effect, exactly like the
    /// Python build.
    /// </summary>
    public static IReadOnlyList<string> NotesForNewVersion(string version)
    {
        string previous;
        try
        {
            previous = File.Exists(AppPaths.VersionFile)
                ? File.ReadAllText(AppPaths.VersionFile).Trim()
                : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            previous = "";
        }

        try
        {
            AppPaths.EnsureDirs();
            File.WriteAllText(AppPaths.VersionFile, version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return previous == version ? Array.Empty<string>() : Notes(version);
    }
}
