using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using UPSGuard.Core.Config;
using UPSGuard.Core.Telegram;

namespace UPSGuard.App;

/// <summary>One allowed Telegram account and what it may do.</summary>
internal sealed class UserRow : INotifyPropertyChanged
{
    public string Id { get; init; } = "";
    public HashSet<string> Rights { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    private string _name = "";
    public string Name
    {
        get => _name;
        set
        {
            _name = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Name)));
        }
    }

    public string Summary => Permissions.Summary(Rights);

    public event PropertyChangedEventHandler? PropertyChanged;

    public void RefreshSummary() =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Summary)));
}

/// <summary>
/// The "Other people" list in the Telegram section: who may command the bot,
/// which rights each one has, and a friendly name looked up from Telegram.
/// </summary>
internal sealed class UserEditor : Grid
{
    private static readonly string[] Order =
        { "view", "alert", "alarm", "policy", "power", "sessions", "remote", "audio", "exec", "names" };

    private readonly ObservableCollection<UserRow> _rows = new();
    private readonly ListView _list;
    private readonly Func<string> _token;
    private readonly Dictionary<string, string> _names;

    public UserEditor(TelegramConfig telegram, Func<string> token)
    {
        _token = token;
        _names = new Dictionary<string, string>(telegram.Names, StringComparer.Ordinal);

        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _list = new ListView { MinHeight = 130, Margin = new Thickness(0, 4, 8, 4) };
        var view = new GridView();
        view.Columns.Add(new GridViewColumn
        {
            Header = "Telegram id",
            Width = 115,
            DisplayMemberBinding = new System.Windows.Data.Binding(nameof(UserRow.Id)),
        });
        view.Columns.Add(new GridViewColumn
        {
            Header = "Name",
            Width = 180,
            DisplayMemberBinding = new System.Windows.Data.Binding(nameof(UserRow.Name)),
        });
        view.Columns.Add(new GridViewColumn
        {
            Header = "Can",
            Width = 260,
            DisplayMemberBinding = new System.Windows.Data.Binding(nameof(UserRow.Summary)),
        });
        _list.View = view;
        _list.ItemsSource = _rows;
        Children.Add(_list);

        var buttons = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };
        buttons.Children.Add(MakeButton("Add...", Add));
        buttons.Children.Add(MakeButton("Edit rights...", EditRights));
        buttons.Children.Add(MakeButton("Remove", Remove));
        buttons.Children.Add(MakeButton("Refresh names", RefreshNames));
        Grid.SetColumn(buttons, 1);
        Children.Add(buttons);

        foreach (var (id, rights) in MergedGrants(telegram))
        {
            _rows.Add(new UserRow
            {
                Id = id,
                Name = _names.GetValueOrDefault(id) is { Length: > 0 } name ? name : "(unknown)",
                Rights = rights,
            });
        }
    }

    private static Button MakeButton(string text, Action action)
    {
        var button = new Button
        {
            Content = text,
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 0, 0, 6),
            MinWidth = 135,
        };
        button.Click += (_, _) => action();
        return button;
    }

    /// <summary>Everyone but the owner, with legacy role lists folded in.</summary>
    private static IEnumerable<(string Id, HashSet<string> Rights)> MergedGrants(TelegramConfig telegram)
    {
        var owners = new HashSet<long>();
        foreach (var value in new[] { telegram.ChatId, telegram.OwnerId })
        {
            if (long.TryParse((value ?? "").Trim(), out var id))
                owners.Add(id);
        }

        var merged = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (key, value) in telegram.Users)
        {
            if (!long.TryParse(key.Trim(), out var id))
                continue;
            merged[id.ToString()] = Permissions.Normalise(value);
        }
        foreach (var entry in telegram.AllowedUsers)
        {
            if (IdOf(entry) is { } id)
            {
                var set = merged.TryGetValue(id.ToString(), out var existing)
                    ? existing
                    : merged[id.ToString()] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                set.UnionWith(Permissions.Presets["viewer"]);
            }
        }
        foreach (var entry in telegram.Admins)
        {
            if (IdOf(entry) is { } id)
            {
                var set = merged.TryGetValue(id.ToString(), out var existing)
                    ? existing
                    : merged[id.ToString()] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                set.UnionWith(Permissions.Catalog.Keys);
            }
        }
        foreach (var owner in owners)
            merged.Remove(owner.ToString());

        return merged
            .OrderBy(pair => long.TryParse(pair.Key, out var id) ? id : long.MaxValue)
            .Select(pair => (pair.Key, pair.Value));
    }

    private static long? IdOf(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.Number when element.TryGetInt64(out var id) => id,
            JsonValueKind.String when long.TryParse(element.GetString(), out var id) => id,
            _ => null,
        };

    private void Add()
    {
        var window = new Window
        {
            Title = "Add a Telegram user",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
        };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock
        {
            Text = "Telegram user id",
            Margin = new Thickness(0, 0, 0, 4),
        });
        var idBox = new TextBox { Padding = new Thickness(6, 4, 6, 4) };
        panel.Children.Add(idBox);
        panel.Children.Add(new TextBlock
        {
            Text = "The name is looked up automatically once that account has messaged " +
                   "the bot. Until then it shows as (unknown).",
            Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80)),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 10),
        });
        var preset = new ComboBox { Padding = new Thickness(6, 3, 6, 3) };
        foreach (var choice in PresetChoices.Keys)
            preset.Items.Add(choice);
        preset.SelectedIndex = 0;
        panel.Children.Add(preset);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0),
        };
        var ok = new Button { Content = "Add", Padding = new Thickness(16, 6, 16, 6), IsDefault = true };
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

        ok.Click += (_, _) =>
        {
            var value = idBox.Text.Trim().TrimStart('@');
            if (!value.All(char.IsAsciiDigit) || value.Length == 0)
            {
                MessageBox.Show(window, "A user id is a number, e.g. 864105847.",
                    "Telegram", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (_rows.Any(row => row.Id == value))
            {
                MessageBox.Show(window, "That id is already in the list.",
                    "Telegram", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var key = (string)preset.SelectedItem;
            var row = new UserRow
            {
                Id = value,
                Name = "(unknown)",
                Rights = new HashSet<string>(
                    Permissions.Presets[PresetChoices[key]], StringComparer.OrdinalIgnoreCase),
            };
            _rows.Add(row);
            window.Close();
            _ = ResolveAsync(row);
        };
        window.ShowDialog();
    }

    private static readonly Dictionary<string, string> PresetChoices = new()
    {
        ["Viewer - status only"] = "viewer",
        ["Operator - status, alarm, sessions, audio"] = "operator",
        ["Power user - everything but shell"] = "poweruser",
        ["Everything, including shell"] = "all",
    };

    private void EditRights()
    {
        if (Selected() is not { } row)
        {
            MessageBox.Show(Window.GetWindow(this), "Pick a person in the list first.", "Telegram",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var window = new Window
        {
            Title = $"Rights for {row.Id}",
            Width = 430,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
        };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock
        {
            Text = $"What may {(row.Name.Length > 0 && row.Name != "(unknown)" ? row.Name : row.Id)} do?",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8),
        });

        var boxes = new Dictionary<string, CheckBox>(StringComparer.OrdinalIgnoreCase);
        foreach (var right in Order)
        {
            if (!Permissions.Catalog.TryGetValue(right, out var description))
                continue;
            var box = new CheckBox
            {
                Content = $"{right} - {description}",
                IsChecked = row.Rights.Contains(right),
                Margin = new Thickness(0, 1, 0, 1),
            };
            boxes[right] = box;
            panel.Children.Add(box);
        }

        var presets = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 8, 0, 0),
        };
        foreach (var (label, key) in new[]
                 {
                     ("Viewer", "viewer"), ("Operator", "operator"),
                     ("Power user", "poweruser"), ("Everything", "all"),
                 })
        {
            var button = new Button
            {
                Content = label,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 4, 0),
            };
            button.Click += (_, _) =>
            {
                foreach (var (right, box) in boxes)
                    box.IsChecked = Permissions.Presets[key].Contains(right);
            };
            presets.Children.Add(button);
        }
        panel.Children.Add(presets);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0),
        };
        var save = new Button { Content = "Save", Padding = new Thickness(16, 6, 16, 6), IsDefault = true };
        var cancel = new Button
        {
            Content = "Cancel",
            Padding = new Thickness(16, 6, 16, 6),
            Margin = new Thickness(8, 0, 0, 0),
            IsCancel = true,
        };
        buttons.Children.Add(save);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        window.Content = panel;

        save.Click += (_, _) =>
        {
            row.Rights = boxes
                .Where(pair => pair.Value.IsChecked == true)
                .Select(pair => pair.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            row.RefreshSummary();
            window.Close();
        };
        window.ShowDialog();
    }

    private void Remove()
    {
        var row = Selected();
        if (row is not null)
            _rows.Remove(row);
    }

    private void RefreshNames()
    {
        foreach (var row in _rows)
            _ = ResolveAsync(row);
    }

    private async Task ResolveAsync(UserRow row)
    {
        var token = _token().Trim();
        if (token.Length == 0)
            return;
        try
        {
            using var client = new TelegramClient(token);
            var name = await client.GetChatNameAsync(row.Id).ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(name))
            {
                row.Name = name;
                _names[row.Id] = name;
            }
        }
        catch (Exception)
        {
            // Naming is best effort - Telegram may not know the id yet.
        }
    }

    private UserRow? Selected() => _list.SelectedItem as UserRow;

    /// <summary>Rights per user id plus any names learned while the window was open.</summary>
    public (Dictionary<string, List<string>> Grants, Dictionary<string, string> Names) Values()
    {
        var grants = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in _rows)
        {
            grants[row.Id] = Order.Where(right => row.Rights.Contains(right)).ToList();
            if (row.Name.Length > 0 && row.Name != "(unknown)")
                names[row.Id] = row.Name;
        }
        return (grants, names);
    }
}
