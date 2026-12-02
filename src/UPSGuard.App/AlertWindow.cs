using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using UPSGuard.Core;

namespace UPSGuard.App;

/// <summary>
/// The full-screen, always-on-top warning shown when a streamed PC is on
/// battery. It has a live countdown and a Cancel button, and sits above
/// whatever is running so it cannot be missed through Moonlight or Parsec.
///
/// One overlay exists at a time; Show/Hide are safe from any thread because
/// they hop onto the WPF dispatcher.
/// </summary>
public sealed class AlertWindow : Window
{
    private readonly DateTimeOffset? _deadline;
    private readonly Action? _onCancel;
    private readonly TextBlock _countdown;
    private readonly DispatcherTimer _timer;

    private AlertWindow(
        DateTimeOffset? deadline, string title, string message,
        Action? onCancel, Color accent, bool countdown)
    {
        _deadline = deadline;
        _onCancel = onCancel;

        Title = "UPSGuard - power lost";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowState = WindowState.Maximized;
        Topmost = true;
        ShowInTaskbar = false;
        Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x07, 0x07));
        ShowActivated = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = 0;
        Top = 0;
        Width = SystemParameters.PrimaryScreenWidth;
        Height = SystemParameters.PrimaryScreenHeight;

        var container = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(40),
        };
        AddText(container, "POWER LOST", 64, accent, FontWeights.Bold, new Thickness(0, 0, 0, 6));
        AddText(container, title, 28, Colors.White, FontWeights.SemiBold, new Thickness(0, 0, 0, 18));
        AddText(container, message, 18, Color.FromRgb(0xE5, 0xE7, 0xEB),
            FontWeights.Normal, new Thickness(0, 0, 0, 28));

        _countdown = AddText(container,
            countdown ? "--:--" : "TIMER OFF", 96,
            countdown ? Color.FromRgb(0xFB, 0xBF, 0x24) : Color.FromRgb(0xF5, 0x9E, 0x0B),
            FontWeights.Bold, new Thickness(0, 0, 0, 6), new FontFamily("Consolas"));
        AddText(container,
            countdown
                ? "until shutdown  -  save your work now"
                : "auto-shutdown is disabled  -  save your work anyway",
            16, Color.FromRgb(0x9C, 0xA3, 0xAF), FontWeights.Normal, new Thickness(0, 0, 0, 30));

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        buttons.Children.Add(MakeButton("CANCEL SHUTDOWN",
            Color.FromRgb(0xB9, 0x1C, 0x1C), Colors.White, 18, CancelPressed, new Thickness(0, 0, 24, 0)));
        buttons.Children.Add(MakeButton("HIDE (countdown continues)",
            Color.FromRgb(0x37, 0x41, 0x51), Color.FromRgb(0xE5, 0xE7, 0xEB), 14, HidePressed,
            new Thickness(0)));
        container.Children.Add(buttons);

        Content = new Grid
        {
            Children =
            {
                container,
                new TextBlock
                {
                    Text = "UPSGuard  -  this PC is on battery. Files are auto-saved; " +
                           "the machine will power down cleanly.",
                    FontSize = 12,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 0, 24),
                },
            },
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();

        var topmost = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        topmost.Tick += (_, _) =>
        {
            if (!IsVisible)
            {
                topmost.Stop();
                return;
            }
            Topmost = false;
            Topmost = true;   // Windows drops topmost when a full-screen app changes mode
        };
        topmost.Start();

        Loaded += (_, _) =>
        {
            Activate();
            Focus();
        };
    }

    private static TextBlock AddText(
        Panel parent, string text, double size, Color colour, FontWeight weight,
        Thickness margin, FontFamily? family = null)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = size,
            FontWeight = weight,
            Foreground = new SolidColorBrush(colour),
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = margin,
        };
        if (family is not null)
            block.FontFamily = family;
        parent.Children.Add(block);
        return block;
    }

    private static Button MakeButton(
        string text, Color background, Color foreground, double size,
        Action onClick, Thickness margin)
    {
        var button = new Button
        {
            Content = text,
            FontSize = size,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(foreground),
            Background = new SolidColorBrush(background),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(28, 14, 28, 14),
            Margin = margin,
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        button.Click += (_, _) => onClick();
        return button;
    }

    private void Tick()
    {
        if (_deadline is not { } deadline)
            return;
        var remaining = (int)Math.Max(0, (deadline - DateTimeOffset.Now).TotalSeconds);
        _countdown.Text = $"{remaining / 60}:{remaining % 60:00}";
    }

    private void CancelPressed()
    {
        Log.Warn("User pressed Cancel in the alert overlay");
        try
        {
            _onCancel?.Invoke();
        }
        catch (Exception ex)
        {
            Log.Error("Alert overlay cancel failed", ex);
        }
        Hide();
    }

    private void HidePressed()
    {
        Log.Info("Alert overlay dismissed by user (countdown continues)");
        Hide();
    }

    // -- static controller --------------------------------------------------- #

    private static AlertWindow? _current;
    private static readonly Log Log = new();

    public static bool IsShowing =>
        _current is { IsVisible: true };

    public static void Show(
        DateTimeOffset? deadline, string title, string message,
        Action? onCancel = null, Color? accent = null, bool countdown = true)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
            return;   // boot monitor (session 0) has no desktop

        dispatcher.BeginInvoke(() =>
        {
            HideOnUiThread();
            var window = new AlertWindow(
                deadline, title, message, onCancel,
                accent ?? Color.FromRgb(0xB9, 0x1C, 0x1C), countdown);
            _current = window;
            try
            {
                window.Show();
            }
            catch (Exception ex)
            {
                Log.Error("Could not show the alert overlay", ex);
                _current = null;
            }
        });
    }

    public static void HideOverlay()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
            return;
        if (dispatcher.CheckAccess())
            HideOnUiThread();
        else
            dispatcher.BeginInvoke(HideOnUiThread);
    }

    private static void HideOnUiThread()
    {
        var window = _current;
        _current = null;
        if (window is null)
            return;
        try
        {
            window.Close();
        }
        catch (InvalidOperationException)
        {
        }
    }
}
