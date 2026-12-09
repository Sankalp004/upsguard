using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using UPSGuard.Core.Config;
using UPSGuard.Core.Probe;

namespace UPSGuard.App;

/// <summary>
/// The network radar: scans the local /24(s), shows every device that answers
/// with its address, DNS name, MAC and web identity, and lets the user pick the
/// one to watch. Picking is non-destructive - the settings window still needs
/// Save before the monitor switches.
/// </summary>
public sealed class DeviceFinderWindow : Window
{
    private readonly PlugConfig _plug;
    private readonly ObservableCollection<DeviceRow> _rows = new();

    private readonly ListView _list;
    private readonly TextBlock _status;
    private readonly TextBlock _tracked;
    private readonly Button _scan;
    private readonly Button _track;

    public LanDevice? Selected { get; private set; }

    public DeviceFinderWindow(Window owner, PlugConfig plug)
    {
        _plug = plug;
        // Create the buttons before the list: the list's selection handler
        // enables the track button, and definite assignment must be visible to
        // the lambda.
        _scan = Button("Scan again", Rescan);
        _track = Button("Track this device", TrackSelected, 8);
        _track.IsDefault = true;
        _track.IsEnabled = false;
        Title = "Find a device";
        Width = 780;
        Height = 560;
        MinWidth = 740;
        MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Owner = owner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
        Background = new SolidColorBrush(Color.FromRgb(0xF6, 0xF7, 0xF9));

        var grid = new Grid { Margin = new Thickness(16) };
        for (var i = 0; i < 5; i++)
            grid.RowDefinitions.Add(new RowDefinition
            {
                Height = i == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto,
            });

        var header = new StackPanel();
        header.Children.Add(new TextBlock
        {
            Text = "Network radar",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
        });
        header.Children.Add(new TextBlock
        {
            Text = "Every device that answers on this local network is listed with its " +
                   "address, DNS name and hardware address. Pick the sensor that goes dark " +
                   "when the mains fails - never a device on the UPS output, which stays " +
                   "alive and would hide the outage.\n\n" +
                   "Test it by cutting power to the plug itself (unplug it or switch its " +
                   "wall socket). Turning the plug off in the Tapo app only cuts the " +
                   "appliance behind it - the plug stays online and cannot see a mains loss.",
            Foreground = new SolidColorBrush(Color.FromRgb(0x4B, 0x55, 0x63)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 8),
        });
        Grid.SetRow(header, 0);
        grid.Children.Add(header);

        _tracked = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0x1F, 0x4E, 0x79)),
            Margin = new Thickness(0, 0, 0, 8),
        };
        Grid.SetRow(_tracked, 1);
        grid.Children.Add(_tracked);

        _list = new ListView { ItemsSource = _rows };
        var view = new GridView();
        view.Columns.Add(Column("Address", nameof(DeviceRow.Address), 95));
        view.Columns.Add(Column("DNS name", nameof(DeviceRow.DnsName), 90));
        view.Columns.Add(Column("Hardware (MAC)", nameof(DeviceRow.Mac), 125));
        view.Columns.Add(Column("Ports", nameof(DeviceRow.Ports), 45));
        view.Columns.Add(Column("What it says", nameof(DeviceRow.Says), 235));
        view.Columns.Add(Column("Note", nameof(DeviceRow.Note), 95));
        _list.View = view;
        _list.SelectionChanged += (_, _) =>
            _track.IsEnabled = _list.SelectedItem is DeviceRow;
        _list.MouseDoubleClick += (_, _) => TrackSelected();
        Grid.SetRow(_list, 2);
        grid.Children.Add(_list);

        _status = new TextBlock
        {
            Text = "Starting the scan...",
            Foreground = new SolidColorBrush(Color.FromRgb(0x4B, 0x55, 0x63)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
        };
        Grid.SetRow(_status, 3);
        grid.Children.Add(_status);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0),
        };
        var cancel = Button("Cancel", Close, 8);
        cancel.IsCancel = true;
        buttons.Children.Add(_scan);
        buttons.Children.Add(cancel);
        buttons.Children.Add(_track);
        Grid.SetRow(buttons, 4);
        grid.Children.Add(buttons);

        Content = grid;
        Loaded += (_, _) => Rescan();
    }

    private static Button Button(string text, Action action, double leftMargin = 0)
    {
        var button = new Button
        {
            Content = text,
            Padding = new Thickness(14, 7, 14, 7),
            Margin = new Thickness(leftMargin, 0, 0, 0),
        };
        button.Click += (_, _) => action();
        return button;
    }

    private static GridViewColumn Column(string header, string property, double width) =>
        new()
        {
            Header = header,
            Width = width,
            DisplayMemberBinding = new Binding(property),
        };

    private async void Rescan()
    {
        _scan.IsEnabled = false;
        _track.IsEnabled = false;
        _rows.Clear();
        _status.Text = "Pinging the local network and reading the ARP cache...";

        try
        {
            IReadOnlyList<int> ports = _plug.Ports.Count > 0
                ? _plug.Ports
                : new[] { 80, 443 };
            var devices = await Task.Run(() => LanScanner.ScanAsync(ports));

            var currentMac = ProbeClient.NormaliseMac(_plug.Mac);
            foreach (var device in devices)
            {
                _rows.Add(new DeviceRow
                {
                    Address = device.Host,
                    DnsName = device.DnsName ?? "-",
                    Mac = device.Mac ?? "-",
                    Ports = device.OpenPorts.Count == 0 ? "-" : string.Join(",", device.OpenPorts),
                    Says = device.Identity.Length == 0 ? "-" : device.Identity,
                    Note = currentMac is not null &&
                           string.Equals(device.Mac, currentMac, StringComparison.OrdinalIgnoreCase)
                        ? "tracked"
                        : "",
                    Device = device,
                });
            }

            _status.Text = devices.Count == 0
                ? "No device answered. Check that this PC and the sensor share a network."
                : $"{devices.Count} device(s) answered. Double-click a row, or select it and " +
                  "press Track this device.";
            UpdateTrackedLine(devices, currentMac);

            // Put the cursor on the sensor that is already watched: its "tracked"
            // note is visible and Track is not armed for a different device.
            var tracked = _rows.FirstOrDefault(row => row.Note.Length > 0);
            if (tracked is not null)
            {
                _list.SelectedItem = tracked;
                _list.ScrollIntoView(tracked);
            }
        }
        catch (Exception ex)
        {
            _status.Text = $"Scan failed: {ex.Message}";
        }
        finally
        {
            _scan.IsEnabled = true;
        }
    }

    private void UpdateTrackedLine(IReadOnlyList<LanDevice> devices, string? currentMac)
    {
        var host = _plug.Host.Trim();
        var name = currentMac is not null && _plug.Labels.TryGetValue(currentMac, out var byMac)
            ? byMac
            : _plug.Labels.TryGetValue(host, out var byHost) ? byHost : "";
        var label = name.Length > 0 ? name : "(unnamed)";
        var seen = currentMac is not null
            ? devices.FirstOrDefault(device =>
                string.Equals(device.Mac, currentMac, StringComparison.OrdinalIgnoreCase))
            : null;
        var seenText = seen is null
            ? "not seen in this scan"
            : $"answering at {seen.Host}" + (seen.DnsName is { Length: > 0 } dns
                ? $" as {dns}" : "");
        _tracked.Text = $"Currently tracking: {label} " +
                        $"({ProbeClient.NormaliseMac(_plug.Mac) ?? "no MAC"}) at {host} - {seenText}.";
        if (seen is not null)
        {
            foreach (var row in _rows)
                row.Note = row.Device is not null && ReferenceEquals(row.Device, seen)
                    ? "tracked"
                    : "";
        }
    }

    private void TrackSelected()
    {
        if (_list.SelectedItem is not DeviceRow { Device: { } device })
            return;
        Selected = device;
        DialogResult = true;
    }

    private sealed class DeviceRow
    {
        public string Address { get; init; } = "";
        public string DnsName { get; init; } = "";
        public string Mac { get; init; } = "";
        public string Ports { get; init; } = "";
        public string Says { get; init; } = "";
        public string Note { get; set; } = "";
        public LanDevice? Device { get; init; }
    }
}
