using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using UPSGuard.Core;

namespace UPSGuard.App;

/// <summary>A small always-refreshing view of the tail of upsguard.log.</summary>
public sealed class LogWindow : Window
{
    private readonly TextBox _view;
    private readonly DispatcherTimer _timer;

    public LogWindow()
    {
        Title = "UPSGuard - live log";
        Width = 900;
        Height = 540;
        MinWidth = 640;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Segoe UI");
        Background = new SolidColorBrush(Color.FromRgb(0xF6, 0xF7, 0xF9));

        var grid = new Grid { Margin = new Thickness(12) };
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _view = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            TextWrapping = TextWrapping.NoWrap,
        };
        grid.Children.Add(_view);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0),
        };
        var open = new Button
        {
            Content = "Open log folder",
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0, 0, 8, 0),
        };
        open.Click += (_, _) => OpenLogFolder();
        var close = new Button { Content = "Close", Padding = new Thickness(16, 5, 16, 5) };
        close.Click += (_, _) => Close();
        buttons.Children.Add(open);
        buttons.Children.Add(close);
        Grid.SetRow(buttons, 1);
        grid.Children.Add(buttons);

        Content = grid;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) =>
        {
            Refresh();
            _timer.Start();
        };
        Closed += (_, _) => _timer.Stop();
    }

    private void Refresh()
    {
        try
        {
            if (!File.Exists(AppPaths.LogFile))
            {
                _view.Text = "(no log file yet)";
                return;
            }
            using var stream = new FileStream(AppPaths.LogFile, FileMode.Open,
                FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var lines = new List<string>();
            while (reader.ReadLine() is { } line)
                lines.Add(line);
            var start = Math.Max(0, lines.Count - 400);
            _view.Text = string.Join(Environment.NewLine, lines.Skip(start));
            _view.ScrollToEnd();
        }
        catch (Exception ex)
        {
            _view.Text = $"(could not read the log: {ex.Message})";
        }
    }

    private void OpenLogFolder()
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.LogDir}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception)
        {
            // Explorer is best effort.
        }
    }
}
