using System.Threading;
using System.Windows;
using UPSGuard.Core;
using UPSGuard.Core.Config;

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
        AppPaths.EnsureDirs();

        _instanceMutex = new Mutex(true, AppPaths.SingleInstanceName(), out var isFirst);
        if (!isFirst)
        {
            System.Windows.MessageBox.Show(
                "UPSGuard is already running. Look for the tray icon near the clock.",
                "UPSGuard", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        var config = ConfigStore.Load();
        Logger = new Log { Minimum = ParseLevel(config.Logging.Level) };
        Logger.Info($"UPSGuard {AppPaths.AppVersion} (C#) starting from {AppPaths.InstallDir}");

        _service = new MonitoringService(config, Logger);
        _tray = new TrayIcon(_service, Logger);
        _tray.OpenRequested += (_, _) => ShowWindow();
        _tray.ExitRequested += (_, _) => ExitApp();

        _window = new MainWindow(_service, Logger);
        _window.HiddenToTray += (_, _) => _window.Hide();
        _window.ExitRequested += (_, _) => ExitApp();

        _service.Start();

        if (e.Args.Contains("--tray", StringComparer.OrdinalIgnoreCase))
            _window.Hide();
        else
            _window.Show();

        _tray.Show();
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
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _service?.Dispose();
        _instanceMutex?.Dispose();
        base.OnExit(e);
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
