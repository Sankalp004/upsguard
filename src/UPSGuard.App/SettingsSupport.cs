using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace UPSGuard.App;

/// <summary>
/// Two-column settings form: labels on the left, controls on the right. Keeps
/// the settings window readable without a wall of XAML.
/// </summary>
internal sealed class FormBuilder
{
    private readonly Grid _grid = new();
    private int _row;

    public FormBuilder()
    {
        _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(240) });
        _grid.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(1, GridUnitType.Star),
        });
        _grid.Margin = new Thickness(0, 4, 0, 0);
    }

    public Grid Grid => _grid;

    /// <summary>
    /// A Grid has no rows until they are declared, and Grid.Row is clamped to the
    /// last row. Without this every control lands in row 0 and they overlap, so
    /// make sure each row we address exists before placing anything in it.
    /// </summary>
    private void EnsureRow(int row)
    {
        while (_grid.RowDefinitions.Count <= row)
            _grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
    }

    public void Add(string label, FrameworkElement control, string? hint = null)
    {
        EnsureRow(_row);
        var text = new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 12, 4),
        };
        Grid.SetRow(text, _row);
        Grid.SetColumn(text, 0);
        Grid.SetRow(control, _row);
        Grid.SetColumn(control, 1);
        control.Margin = new Thickness(0, 4, 0, 4);
        control.HorizontalAlignment = HorizontalAlignment.Stretch;
        _grid.Children.Add(text);
        _grid.Children.Add(control);
        _row++;

        if (hint is not null)
        {
            EnsureRow(_row);
            var hintBlock = new TextBlock
            {
                Text = hint,
                Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80)),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 4),
            };
            Grid.SetRow(hintBlock, _row);
            Grid.SetColumn(hintBlock, 1);
            _grid.Children.Add(hintBlock);
            _row++;
        }
    }

    public void Full(FrameworkElement control, string? hint = null)
    {
        EnsureRow(_row);
        Grid.SetRow(control, _row);
        Grid.SetColumn(control, 0);
        Grid.SetColumnSpan(control, 2);
        control.Margin = new Thickness(0, 6, 0, 6);
        _grid.Children.Add(control);
        _row++;
        if (hint is not null)
        {
            EnsureRow(_row);
            var hintBlock = new TextBlock
            {
                Text = hint,
                Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80)),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6),
            };
            Grid.SetRow(hintBlock, _row);
            Grid.SetColumn(hintBlock, 0);
            Grid.SetColumnSpan(hintBlock, 2);
            _grid.Children.Add(hintBlock);
            _row++;
        }
    }

    public TextBox Entry(string label, string value, string? hint = null)
    {
        var box = new TextBox
        {
            Text = value,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(6, 4, 6, 4),
        };
        Add(label, box, hint);
        return box;
    }

    /// <summary>A masked field with a Show/Hide toggle, like the Python build.</summary>
    public Grid SecretEntry(string label, string value, string? hint = null)
    {
        var box = new PasswordBox
        {
            Password = value,
            Padding = new Thickness(6, 4, 6, 4),
        };
        var plain = new TextBox
        {
            Text = value,
            Visibility = Visibility.Collapsed,
            Padding = new Thickness(6, 4, 6, 4),
        };
        var reveal = new Button
        {
            Content = "Show",
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(6, 0, 0, 0),
        };

        // The two inputs share one cell; the toggle button lives beside them so
        // it stays reachable while the plain-text view is showing.
        var content = new Grid();
        content.Children.Add(box);
        content.Children.Add(plain);

        var outer = new Grid();
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        outer.Children.Add(content);
        Grid.SetColumn(reveal, 1);
        outer.Children.Add(reveal);

        reveal.Click += (_, _) =>
        {
            if (box.Visibility == Visibility.Visible)
            {
                plain.Text = box.Password;
                box.Visibility = Visibility.Collapsed;
                plain.Visibility = Visibility.Visible;
                reveal.Content = "Hide";
            }
            else
            {
                box.Password = plain.Text;
                plain.Visibility = Visibility.Collapsed;
                box.Visibility = Visibility.Visible;
                reveal.Content = "Show";
            }
        };

        Add(label, outer, hint);
        // Store the two inputs on the control so the caller can read either one.
        outer.Tag = new SecretPair(box, plain);
        return outer;
    }

    public CheckBox Check(string label, bool value, string? hint = null)
    {
        EnsureRow(_row);
        var box = new CheckBox
        {
            Content = label,
            IsChecked = value,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 4),
        };
        Grid.SetRow(box, _row);
        Grid.SetColumn(box, 0);
        Grid.SetColumnSpan(box, 2);
        _grid.Children.Add(box);
        _row++;
        if (hint is not null)
        {
            EnsureRow(_row);
            var hintBlock = new TextBlock
            {
                Text = hint,
                Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80)),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(20, 0, 0, 6),
            };
            Grid.SetRow(hintBlock, _row);
            Grid.SetColumn(hintBlock, 0);
            Grid.SetColumnSpan(hintBlock, 2);
            _grid.Children.Add(hintBlock);
            _row++;
        }
        return box;
    }

    public ComboBox Combo(string label, string value, params string[] choices)
    {
        var combo = new ComboBox { Padding = new Thickness(6, 3, 6, 3) };
        foreach (var choice in choices)
            combo.Items.Add(choice);
        combo.SelectedItem = choices.Contains(value) ? value : choices.FirstOrDefault();
        Add(label, combo);
        return combo;
    }

    public TextBox Spin(string label, double value, string? suffix = null)
    {
        var box = new TextBox
        {
            Text = value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(6, 4, 6, 4),
        };
        if (suffix is not null)
        {
            var text = new TextBlock
            {
                Text = suffix,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                Foreground = new SolidColorBrush(Color.FromRgb(0x4B, 0x55, 0x63)),
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            box.Width = 90;
            row.Children.Add(box);
            row.Children.Add(text);
            Add(label, row);
        }
        else
        {
            box.Width = 90;
            box.HorizontalAlignment = HorizontalAlignment.Left;
            Add(label, box);
        }
        return box;
    }
}

internal sealed record SecretPair(PasswordBox Masked, TextBox Plain)
{
    public string Value => Masked.Visibility == Visibility.Visible
        ? Masked.Password
        : Plain.Text;
}

/// <summary>One-line text prompt used for renaming a plug.</summary>
internal static class TextPrompt
{
    public static string? Ask(Window owner, string title, string question, string initial)
    {
        var window = new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Background = new SolidColorBrush(Color.FromRgb(0xF6, 0xF7, 0xF9)),
        };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock
        {
            Text = question,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        });
        var box = new TextBox
        {
            Text = initial,
            Padding = new Thickness(6, 4, 6, 4),
        };
        panel.Children.Add(box);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0),
        };
        var ok = new Button { Content = "OK", Padding = new Thickness(16, 6, 16, 6), IsDefault = true };
        var cancel = new Button
        {
            Content = "Cancel",
            Padding = new Thickness(16, 6, 16, 6),
            Margin = new Thickness(8, 0, 0, 0),
            IsCancel = true,
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        window.Content = panel;

        string? result = null;
        ok.Click += (_, _) =>
        {
            result = box.Text.Trim();
            window.Close();
        };
        window.Loaded += (_, _) =>
        {
            box.SelectAll();
            box.Focus();
        };
        window.ShowDialog();
        return result;
    }
}
