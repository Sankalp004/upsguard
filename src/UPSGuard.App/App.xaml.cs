using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using UPSGuard.Core;
using UPSGuard.Core.Boot;
using UPSGuard.Core.Config;
using UPSGuard.Core.Probe;
using UPSGuard.Core.Power;

namespace UPSGuard.App;

public partial class App : System.Windows.Application
{
    private Mutex? _instanceMutex;
    private MonitoringService? _service;
    private TrayIcon? _tray;
    private MainWindow? _window;

    public static Log Logger { get; private set; } = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // --data / --config must be applied before AppPaths is first touched.
        var args = StripArguments(e.Args);
        if (args.DataDir is not null)
            Environment.SetEnvironmentVariable("UPSGUARD_DATA", args.DataDir);
        if (args.ConfigPath is not null)
            AppPaths.UseConfigFile(args.ConfigPath);
        AppPaths.EnsureDirs();

        if (args.Has("--watchdog"))
        {
            Core.Watchdog.Watchdog.Run();
            Shutdown();
            return;
        }

        if (args.Has("--boot-check"))
        {
            Shutdown(BootCoordinator.RunBootCheck());
            return;
        }

        if (args.Has("--check"))
        {
            Shutdown(Core.Cli.Cli.CheckAsync(ConfigStore.Load()).GetAwaiter().GetResult());
            return;
        }

        if (args.Has("--discover"))
        {
            Shutdown(Core.Cli.Cli.DiscoverAsync(ConfigStore.Load()).GetAwaiter().GetResult());
            return;
        }

        if (args.Has("--scan"))
        {
            Shutdown(Core.Cli.Cli.ScanAsync(ConfigStore.Load()).GetAwaiter().GetResult());
            return;
        }

        if (args.Has("--status"))
        {
            Shutdown(Core.Cli.Cli.Status());
            return;
        }

        if (args.Has("--cancel"))
        {
            Shutdown(Core.Cli.Cli.Cancel());
            return;
        }

        if (args.Has("--enable"))
        {
            Shutdown(Core.Cli.Cli.SetEnabled(true));
            return;
        }

        if (args.Has("--disable"))
        {
            Shutdown(Core.Cli.Cli.SetEnabled(false));
            return;
        }

        if (args.Has("--enable-autosave"))
        {
            Shutdown(Core.Cli.Cli.EnableAutoSave());
            return;
        }

        if (args.Value("--timer") is { } timer)
        {
            var on = timer.Equals("on", StringComparison.OrdinalIgnoreCase);
            Shutdown(Core.Cli.Cli.SetTimer(on));
            return;
        }

        if (args.Value("--delay") is { } delay)
        {
            Shutdown(Core.Cli.Cli.SetDelay(ConfigStore.Load(), delay));
            return;
        }

        if (args.Has("--test-notify"))
        {
            Shutdown(Core.Cli.Cli.TestNotifyAsync(ConfigStore.Load()).GetAwaiter().GetResult());
            return;
        }

        if (args.Has("--telegram-id"))
        {
            Shutdown(Core.Cli.Cli.TelegramIdsAsync(ConfigStore.Load()).GetAwaiter().GetResult());
            return;
        }

        if (args.Has("--diagnostics"))
        {
            Shutdown(Core.Cli.Cli.DiagnosticsAsync(ConfigStore.Load(), args.Value("--diagnostics"))
                .GetAwaiter().GetResult());
            return;
        }

        if (args.Has("--update-check"))
        {
            Shutdown(Core.Cli.Cli.UpdateCheckAsync().GetAwaiter().GetResult());
            return;
        }

        if (args.Has("--history"))
        {
            _ = int.TryParse(args.Value("--history"), out var events);
            Shutdown(Core.Cli.Cli.History(events > 0 ? events : 15));
            return;
        }

        if (args.Has("--test-alert"))
        {
            RunTestAlert(args);
            return;
        }

        if (args.Has("--simulate-outage"))
        {
            RunSimulation(args);
            return;
        }

        if (args.Has("--install-boot"))
        {
            if (!BootInstaller.IsElevated())
            {
                Shutdown(RunElevated(
                    $"--install-boot --data \"{AppPaths.DataDir}\"",
                    () => BootInstaller.Install()));
                return;
            }
            Shutdown(BootInstaller.Install() ? 0 : 1);
            return;
        }

        if (args.Has("--remove-boot"))
        {
            if (!BootInstaller.IsElevated())
            {
                Shutdown(RunElevated(
                    $"--remove-boot --data \"{AppPaths.DataDir}\"",
                    () => BootInstaller.Remove()));
                return;
            }
            Shutdown(BootInstaller.Remove() ? 0 : 1);
            return;
        }

        if (args.Has("--uninstall-cleanup"))
        {
            if (!BootInstaller.IsElevated() && !args.Has("--elevated"))
            {
                Shutdown(RunElevated($"--uninstall-cleanup --elevated --data \"{AppPaths.DataDir}\"",
                    UninstallCleanup));
                return;
            }
            Shutdown(UninstallCleanup() ? 0 : 1);
            return;
        }

        if (args.Has("--boot"))
        {
            RunHeadless();
            return;
        }

        RunTray(args);
    }

    /// <summary>The pre-sign-in monitor: no window, no tray, SYSTEM session.</summary>
    private void RunHeadless()
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        _instanceMutex = new Mutex(true, AppPaths.SingleInstanceName(), out var isFirst);
        if (!isFirst)
        {
            BootCoordinator.Note("Boot monitor already running - exiting");
            Shutdown();
            return;
        }

        var config = ConfigStore.Load();
        Logger = new Log { Minimum = ParseLevel(config.Logging.Level) };
        Logger.Info($"Boot monitor starting (pid {Environment.ProcessId}, v{AppPaths.AppVersion})");

        File.Delete(AppPaths.ExitFile);
        BootCoordinator.WritePid(AppPaths.HeadlessFile);

        _service = new MonitoringService(config, Logger);
        _service.Start();

        var stop = new CancellationTokenSource();
        var watcher = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                if (BootCoordinator.TakeoverRequested() ||
                    BootCoordinator.OwnerPid(AppPaths.UiFile) is not null)
                {
                    Logger.Info("Tray app is taking over");
                    stop.Cancel();
                    return;
                }
                try
                {
                    await Task.Delay(1000, stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        });

        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var exit = new Thread(() =>
        {
            watcher.Wait();
            Dispatcher.Invoke(() =>
            {
                _service?.Stop();
                BootCoordinator.ClearTakeover();
                BootCoordinator.RemoveOwn(AppPaths.HeadlessFile);
                Logger.Info("Boot monitor stopped");
                Shutdown();
            });
        });
        exit.IsBackground = true;
        exit.Start();
    }

    private void RunTray(ParsedArgs args)
    {
        _instanceMutex = new Mutex(true, AppPaths.SingleInstanceName(), out var isFirst);
        if (!isFirst)
        {
            // A second launch asks the running copy to show a window.
            var request = args.Has("--settings") ? AppPaths.SettingsFile : AppPaths.ShowFile;
            File.WriteAllText(request, DateTime.Now.ToString("O"));
            Shutdown();
            return;
        }

        var config = ConfigStore.Load();
        Logger = new Log { Minimum = ParseLevel(config.Logging.Level) };
        Logger.Info($"UPSGuard {AppPaths.AppVersion} (C#) starting from {AppPaths.InstallDir}");

        var wasHeadless = BootCoordinator.OwnerPid(AppPaths.HeadlessFile) is not null;
        BootCoordinator.WritePid(AppPaths.UiFile);
        if (!BootCoordinator.RequestTakeover())
        {
            Logger.Error("The boot monitor did not hand over - leaving it in charge");
            BootCoordinator.RemoveOwn(AppPaths.UiFile);
            Shutdown(4);
            return;
        }
        if (File.Exists(AppPaths.ExitFile))
            File.Delete(AppPaths.ExitFile);

        _service = new MonitoringService(config, Logger, takeoverFromBoot: wasHeadless);
        _service.TestAlertRequested += (_, request) =>
        {
            _ = Dispatcher.BeginInvoke(() =>
            {
                AlertWindow.Show(
                    DateTimeOffset.Now.AddSeconds(request.Seconds),
                    request.Title,
                    request.Message,
                    () => _service.RequestCancel("cancelled on screen"));
                _ = Task.Delay(TimeSpan.FromSeconds(request.Seconds + 1.5))
                    .ContinueWith(_ => AlertWindow.HideOverlay(), TaskScheduler.Default);
            });
        };

        _tray = new TrayIcon(_service, Logger);
        _tray.OpenRequested += (_, _) => ShowWindow();
        _tray.SettingsRequested += (_, _) => ShowSettings();
        _tray.LiveLogRequested += (_, _) => ShowLiveLog();
        _tray.ExitRequested += (_, _) => ExitApp();

        _window = new MainWindow(_service, Logger);
        _window.HiddenToTray += (_, _) => _window.Hide();
        _window.SettingsRequested += (_, _) => ShowSettings();
        _window.ExitRequested += (_, _) => ExitApp();

        _service.Start();

        if (args.Has("--tray") || args.Has("--minimized"))
            _window.Hide();
        else
            _window.Show();

        _tray.Show();

        // A fresh install has no sensor yet. Ask for the initial address, then
        // the app can learn the MAC and start monitoring.
        if (string.IsNullOrWhiteSpace(config.Plug.Host) && !args.Has("--settings"))
        {
            _window.Hide();
            ShowSettings();
        }

        if (args.Has("--settings"))
        {
            _window.Hide();
            ShowSettings();
        }

        // Another launch cannot create a second tray; it drops a request file.
        var requests = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        requests.Tick += (_, _) =>
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                TryDelete(AppPaths.SettingsFile);
                ShowSettings();
            }
            if (File.Exists(AppPaths.ShowFile))
            {
                TryDelete(AppPaths.ShowFile);
                ShowWindow();
            }
        };
        requests.Start();

        if (wasHeadless)
            Logger.Info("Took over from the boot monitor");
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }

    private void ShowSettings()
    {
        if (_service is null)
            return;
        // One window at a time; a second request just raises the open one.
        foreach (Window window in Windows)
        {
            if (window is SettingsWindow existing)
            {
                existing.Activate();
                return;
            }
        }
        var settings = new SettingsWindow(_service, Logger);
        settings.Show();
    }

    private void ShowLiveLog()
    {
        foreach (Window window in Windows)
        {
            if (window is LogWindow existing)
            {
                existing.Activate();
                return;
            }
        }
        new LogWindow().Show();
    }

    /// <summary>Remove every trace of UPSGuard for the uninstaller.</summary>
    private static bool UninstallCleanup()
    {
        var ok = BootInstaller.Remove();
        Autostart.SetEnabled(false);
        try
        {
            if (Directory.Exists(AppPaths.DataDir))
                Directory.Delete(AppPaths.DataDir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"Could not remove the data folder: {ex.Message}");
            ok = false;
        }
        return ok;
    }

    /// <summary>Re-launch a privileged action through UAC so SYSTEM tasks can be managed.</summary>
    private static int RunElevated(string arguments, Func<bool> fallback)
    {
        try
        {
            var exe = Environment.ProcessPath ?? Path.Combine(AppPaths.InstallDir, "UPSGuard.exe");
            using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe,
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas",
            });
            if (child is null)
                return fallback() ? 0 : 1;
            child.WaitForExit();
            return child.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // The user declined UAC. Still do what a normal user can.
            return fallback() ? 0 : 1;
        }
    }

    /// <summary>Preview the full-screen alert exactly as it appears during an outage.</summary>
    private void RunTestAlert(ParsedArgs args)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var seconds = int.TryParse(args.Value("--test-alert"), out var parsed)
            ? Math.Max(3, parsed)
            : 12;

        AlertWindow.Show(
            DateTimeOffset.Now.AddSeconds(seconds),
            "Test: mains power lost",
            "This is what you will see when the UPS takes over.\n" +
            "Save your work. Press Cancel to abort the shutdown.",
            () => Logger.Info("Test alert cancel button pressed"));

        var timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(seconds + 1),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            AlertWindow.HideOverlay();
            Shutdown();
        };
        timer.Start();
    }

    /// <summary>
    /// Walk through the real detection and countdown flow with a plug that never
    /// answers. Dry-run unless --really-shut-down is also given.
    /// </summary>
    private void RunSimulation(ParsedArgs args)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var config = ConfigStore.Load();
        config.Detection.PollIntervalSeconds = Math.Min(config.Detection.PollIntervalSeconds, 4);
        config.Detection.ConfirmRecheckSeconds = Math.Min(config.Detection.ConfirmRecheckSeconds, 2);
        config.Detection.LanDownGraceSeconds = Math.Min(config.Detection.LanDownGraceSeconds, 6);
        config.Detection.PartialAlertSeconds = Math.Min(config.Detection.PartialAlertSeconds, 12);
        config.Shutdown.DelaySeconds = Math.Min(config.Shutdown.DelaySeconds, 20);
        config.DryRun = !args.Has("--really-shut-down");

        Logger = new Log { Minimum = ParseLevel(config.Logging.Level) };
        Core.Cli.Cli.PrepareConsole();
        Console.WriteLine(config.DryRun
            ? "Simulating an outage (dry run - nothing will power off)."
            : "Simulating an outage and --really-shut-down is set.");

        _service = new MonitoringService(config, Logger, new SimulatedProbeClient());
        _service.Start();

        var total = config.Shutdown.DelaySeconds + (config.DryRun ? 30 : 15);
        var timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(total),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            Console.WriteLine("Simulation complete.");
            _service?.Stop();
            _service?.Dispose();
            _service = null;
            Shutdown();
        };
        timer.Start();
    }

    private void ShowWindow()
    {
        if (_window is null)
            return;
        _window.Show();
        _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private void ExitApp()
    {
        _service?.Stop();
        _tray?.Dispose();
        _service?.Dispose();
        BootCoordinator.RemoveOwn(AppPaths.UiFile);
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _service?.Dispose();
        BootCoordinator.RemoveOwn(AppPaths.UiFile);
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }

    private sealed record ParsedArgs(string[] Raw, string? DataDir, string? ConfigPath)
    {
        public bool Has(string flag) =>
            Raw.Any(arg => arg.Equals(flag, StringComparison.OrdinalIgnoreCase));

        /// <summary>Value after a flag, or after `flag=`, as long as it is not another flag.</summary>
        public string? Value(string flag)
        {
            var prefix = flag + "=";
            for (var i = 0; i < Raw.Length; i++)
            {
                var arg = Raw[i];
                if (arg.Equals(flag, StringComparison.OrdinalIgnoreCase))
                {
                    return i + 1 < Raw.Length && !Raw[i + 1].StartsWith("--")
                        ? Raw[i + 1]
                        : null;
                }
                if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return arg[prefix.Length..];
            }
            return null;
        }
    }

    private static ParsedArgs StripArguments(string[] raw)
    {
        string? dataDir = null;
        string? configPath = null;
        var kept = new List<string>();
        for (var i = 0; i < raw.Length; i++)
        {
            var arg = raw[i];
            if (arg.Equals("--data", StringComparison.OrdinalIgnoreCase) && i + 1 < raw.Length)
            {
                dataDir = raw[++i];
                continue;
            }
            if (arg.StartsWith("--data=", StringComparison.OrdinalIgnoreCase))
            {
                dataDir = arg["--data=".Length..];
                continue;
            }
            if (arg.Equals("--config", StringComparison.OrdinalIgnoreCase) && i + 1 < raw.Length)
            {
                configPath = raw[++i];
                continue;
            }
            if (arg.StartsWith("--config=", StringComparison.OrdinalIgnoreCase))
            {
                configPath = arg["--config=".Length..];
                continue;
            }
            kept.Add(arg);
        }
        return new ParsedArgs(kept.ToArray(), dataDir, configPath);
    }

    private static LogLevel ParseLevel(string level) =>
        level.Trim().ToUpperInvariant() switch
        {
            "DEBUG" => LogLevel.Debug,
            "WARN" or "WARNING" => LogLevel.Warn,
            "ERROR" => LogLevel.Error,
            _ => LogLevel.Info,
        };
}
