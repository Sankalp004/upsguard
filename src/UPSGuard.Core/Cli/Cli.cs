using System.Runtime.InteropServices;
using System.Text.Json;
using UPSGuard.Core.Config;
using UPSGuard.Core.Editor;
using UPSGuard.Core.Lifecycle;
using UPSGuard.Core.Notify;
using UPSGuard.Core.Power;
using UPSGuard.Core.Probe;
using UPSGuard.Core.Telegram;

namespace UPSGuard.Core.Cli;

/// <summary>
/// Console-facing helpers behind the command-line switches. The app is a GUI
/// subsystem exe, so every entry point attaches to the parent terminal (or
/// allocates one when launched from Explorer) before printing.
/// </summary>
public static class Cli
{
    public static async Task<int> CheckAsync(AppConfig config)
    {
        PrepareConsole();
        var probe = new ProbeClient();
        var plug = config.Plug;
        var hosts = plug.AllHosts();
        if (hosts.Count == 0 || hosts.All(string.IsNullOrWhiteSpace))
        {
            Console.WriteLine("plug.host is empty. Run: UPSGuard.exe --discover");
            return 2;
        }

        Console.WriteLine($"UPSGuard {AppPaths.AppVersion} - checking {hosts.Count} device(s)");
        var group = await probe.ProbeGroupAsync(
            hosts, plug.Ports, plug.TimeoutSeconds, plug.PingEnabled,
            plug.Macs, plug.Mac, plug.Labels, detailed: true).ConfigureAwait(false);

        foreach (var result in group.Results)
            Console.WriteLine($"  {group.NameFor(result)} ({result.Host}): {result.Describe()}  [{result.ElapsedMs} ms]");

        Console.WriteLine(group.Reachable
            ? "Result: mains power looks OK (at least one device answered)."
            : "Result: OUTAGE - every monitored device is unreachable.");
        return group.Reachable ? 0 : 1;
    }

    /// <summary>Scan the local /24 network(s) for the plug's web interface.</summary>
    public static async Task<int> DiscoverAsync(AppConfig config)
    {
        PrepareConsole();
        var locals = ProbeClient.LocalIPv4Addresses();
        Console.WriteLine($"Local IPv4: {(locals.Count == 0 ? "none found" : string.Join(", ", locals))}");
        if (locals.Count == 0)
            return 1;

        IReadOnlyList<int> ports = config.Plug.Ports.Count > 0
            ? config.Plug.Ports
            : new[] { 80, 443 };
        Console.WriteLine($"Scanning /24 subnet(s) for hosts with port {string.Join("/", ports)} open ...");
        var found = await new ProbeClient().ScanSubnetAsync(ports).ConfigureAwait(false);
        if (found.Count == 0)
        {
            Console.WriteLine("No candidates found. Check that this PC and the plug share a subnet.");
            return 1;
        }

        Console.WriteLine($"\n{found.Count} candidate host(s):\n");
        Console.WriteLine($"{"IP",-16} {"PORTS",-10} {"MAC",-18} IDENTITY");
        foreach (var entry in found)
            Console.WriteLine(
                $"{entry.Host,-16} {string.Join(",", entry.OpenPorts),-10} " +
                $"{(string.IsNullOrEmpty(entry.Mac) ? "-" : entry.Mac),-18} " +
                $"{(string.IsNullOrEmpty(entry.Identity) ? "-" : entry.Identity)}");
        Console.WriteLine("\nThe plug is the entry whose identity mentions TP-LINK/TP-Link or returned 403.");
        Console.WriteLine("Put that address in config.json under plug.host, then run: UPSGuard.exe --check");
        return 0;
    }

    public static int Status()
    {
        PrepareConsole();
        if (!File.Exists(AppPaths.StateFile))
        {
            Console.WriteLine("No state file - UPSGuard has not run yet.");
            return 0;
        }

        var text = File.ReadAllText(AppPaths.StateFile);
        Console.WriteLine(text);
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.TryGetProperty("deadline", out var deadline) &&
                deadline.ValueKind == JsonValueKind.Number &&
                document.RootElement.TryGetProperty("state", out var state) &&
                state.GetString() == "countdown")
            {
                var left = deadline.GetInt64() - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                Console.WriteLine($"\nCountdown remaining: {CommandRouter.DurationText(Math.Max(0, left))}");
            }
        }
        catch (JsonException)
        {
        }
        return 0;
    }

    public static int Cancel()
    {
        PrepareConsole();
        AppPaths.EnsureDirs();
        File.WriteAllText(AppPaths.CancelFile, DateTime.Now.ToString("O"));
        NativePower.AbortShutdown();
        Console.WriteLine("Cancel requested. A running UPSGuard will stand down on its next poll.");
        Console.WriteLine("Any pending Windows shutdown countdown has also been aborted.");
        return 0;
    }

    public static int SetEnabled(bool enabled)
    {
        PrepareConsole();
        AppPaths.EnsureDirs();
        if (enabled)
        {
            if (File.Exists(AppPaths.PausedFile))
                File.Delete(AppPaths.PausedFile);
            Console.WriteLine("Monitoring enabled. A running UPSGuard will pick this up within a few seconds.");
        }
        else
        {
            File.WriteAllText(AppPaths.PausedFile, DateTime.Now.ToString("O"));
            File.WriteAllText(AppPaths.CancelFile, DateTime.Now.ToString("O"));
            Console.WriteLine("Monitoring disabled. It stays off until you run: UPSGuard.exe --enable");
            Console.WriteLine("A running UPSGuard also cancels any countdown it had started.");
        }
        return 0;
    }

    public static int SetTimer(bool enabled)
    {
        PrepareConsole();
        AppPaths.EnsureDirs();
        if (enabled)
        {
            if (File.Exists(AppPaths.TimerOffFile))
                File.Delete(AppPaths.TimerOffFile);
            Console.WriteLine("Auto-shutdown timer enabled.");
        }
        else
        {
            File.WriteAllText(AppPaths.TimerOffFile, DateTime.Now.ToString("O"));
            Console.WriteLine("Auto-shutdown timer disabled - outages will alert but never power off.");
        }
        Console.WriteLine("A running UPSGuard picks this up immediately.");
        return 0;
    }

    public static int SetDelay(AppConfig config, string text)
    {
        PrepareConsole();
        var current = (int)config.Shutdown.DelaySeconds;
        var seconds = CommandRouter.ParseDuration(text, Math.Max(1, current / 60));
        config.Shutdown.DelaySeconds = seconds;
        try
        {
            ConfigStore.Save(config);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"Could not save {AppPaths.ConfigFile}: {ex.Message}");
            return 1;
        }
        Console.WriteLine($"Shutdown delay set to {CommandRouter.DurationText(seconds)}.");
        Console.WriteLine("A running UPSGuard also applies it to the next outage.");
        return 0;
    }

    public static async Task<int> TestNotifyAsync(AppConfig config)
    {
        PrepareConsole();
        var telegram = config.Notify.Channels.Telegram;
        TelegramClient? client = telegram.IsConfigured ? new TelegramClient(telegram.BotToken) : null;
        try
        {
            var dispatcher = new Dispatcher(config.Notify, client, new Log());
            if (!dispatcher.HasChannels)
            {
                Console.WriteLine("No remote channels are enabled. Configure notify.channels in config.json.");
                return 2;
            }

            var alert = new Alert(
                "UPSGuard test alert",
                $"{Environment.MachineName}: remote alerts are wired up correctly.",
                "info", "test");
            var delivered = await dispatcher.SendNowAsync(alert, TimeSpan.FromSeconds(30))
                .ConfigureAwait(false);
            Console.WriteLine(delivered
                ? "Test alert delivered."
                : "No channel accepted the test alert - check the log for details.");
            return delivered ? 0 : 1;
        }
        finally
        {
            client?.Dispose();
        }
    }

    public static async Task<int> TelegramIdsAsync(AppConfig config)
    {
        PrepareConsole();
        var token = config.Notify.Channels.Telegram.BotToken;
        if (string.IsNullOrWhiteSpace(token))
        {
            Console.WriteLine("Set notify.channels.telegram.bot_token in config.json first.");
            return 2;
        }

        Console.WriteLine("Send a message to your bot in Telegram, then run this again if the list is empty.");
        using var client = new TelegramClient(token);
        IReadOnlyList<TgUpdate> updates;
        try
        {
            updates = await client.GetUpdatesAsync(0, 0).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Console.WriteLine($"Could not reach Telegram: {ex.Message}");
            return 1;
        }

        var seen = new Dictionary<long, string>();
        foreach (var update in updates)
        {
            var message = update.Message ?? update.CallbackQuery?.Message;
            if (message is null)
                continue;
            var name = message.From?.Username ?? message.From?.FirstName ?? message.Chat.Title ?? "";
            seen[message.Chat.Id] = name;
        }
        if (seen.Count == 0)
        {
            Console.WriteLine("No chats found yet - message the bot first, then retry.");
            return 1;
        }
        foreach (var (id, name) in seen)
            Console.WriteLine($"  chat_id: {id}   ({name})");
        Console.WriteLine("\nCopy the id into notify.channels.telegram.chat_id");
        return 0;
    }

    public static int EnableAutoSave()
    {
        PrepareConsole();
        Console.WriteLine("Enabling editor auto-save (existing settings are backed up):");
        foreach (var line in AutoSave.Enable())
            Console.WriteLine($"  {line}");
        Console.WriteLine("\nNote: Word/Excel/Notepad++ auto-recover is a per-app setting; see README.");
        return 0;
    }

    /// <summary>Attach to the terminal that started us, or create one.</summary>
    public static void PrepareConsole()
    {
        if (!AttachConsole(-1))
            AllocConsole();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();
}
