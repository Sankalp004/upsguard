using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using UPSGuard.Core;
using UPSGuard.Core.Boot;
using UPSGuard.Core.Config;
using UPSGuard.Core.Diagnostics;
using UPSGuard.Core.Probe;
using UPSGuard.Core.Quiet;
using UPSGuard.Core.Telegram;
using UPSGuard.Core.Updates;
using Alert = UPSGuard.Core.Notify.Alert;
using NotifyDispatcher = UPSGuard.Core.Notify.Dispatcher;

namespace UPSGuard.App;

/// <summary>
/// The settings window: plugs, shutdown, alerts, Telegram and the log viewer.
/// It edits a copy of config.json and hands the result to the running monitor,
/// so nothing changes until Save is pressed.
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly MonitoringService _service;
    private readonly Log _log;
    private readonly AppConfig _config;
    private readonly bool _bootInitial;
    private readonly DispatcherTimer _logTimer;

    // Plugs
    private TextBox _host = null!;
    private TextBox _name = null!;
    private TextBox _extra = null!;
    private TextBox _mac = null!;
    private CheckBox _trackByMac = null!;
    private TextBox _timeout = null!;
    private CheckBox _ping = null!;
    private TextBlock _checkStatus = null!;
    private Button _checkButton = null!;
    private string _macLearnedFor = "";
    private bool _macBusy;
    private readonly ObservableCollection<PlugNameRow> _nameRows = new();
    private ListView _names = null!;

    // Shutdown
    private CheckBox _timer = null!;
    private TextBox _delayMinutes = null!;
    private ComboBox _mode = null!;
    private CheckBox _restore = null!;
    private CheckBox _force = null!;
    private CheckBox _dryRun = null!;
    private TextBox _comment = null!;
    private TextBox _commands = null!;
    private TextBox _poll = null!;
    private TextBox _threshold = null!;
    private TextBox _confirm = null!;
    private ComboBox _policy = null!;
    private TextBox _lanGrace = null!;
    private TextBox _snooze = null!;
    private TextBox _partial = null!;

    // Alerts
    private CheckBox _overlay = null!;
    private TextBox _beep = null!;
    private TextBox _repeat = null!;
    private CheckBox _announceStartup = null!;
    private CheckBox _announceShutdown = null!;
    private CheckBox _announceSessionEnd = null!;
    private CheckBox _dndOn = null!;
    private TextBox _dndStart = null!;
    private TextBox _dndEnd = null!;
    private ComboBox _dndMode = null!;
    private CheckBox _dndKeep = null!;
    private TextBlock _dndStatus = null!;
    private readonly CheckBox[] _dayBoxes = new CheckBox[7];
    private CheckBox _tgOn = null!;
    private TextBox _tgChat = null!;
    private TextBox _tgOwner = null!;
    private CheckBox _tgCancel = null!;
    private Grid _tgToken = null!;
    private Grid _tgExec = null!;
    private Grid _tgExecAdmin = null!;
    private UserEditor _users = null!;
    private CheckBox _ntfyOn = null!;
    private TextBox _ntfyServer = null!;
    private TextBox _ntfyTopic = null!;
    private CheckBox _hookOn = null!;
    private TextBox _hookUrl = null!;
    private ComboBox _hookFormat = null!;
    private CheckBox _mailOn = null!;
    private TextBox _mailHost = null!;
    private TextBox _mailPort = null!;
    private CheckBox _mailTls = null!;
    private TextBox _mailUser = null!;
    private Grid _mailPass = null!;
    private TextBox _mailFrom = null!;
    private TextBox _mailTo = null!;

    // General
    private CheckBox _autostart = null!;
    private ComboBox _logLevel = null!;
    private CheckBox _boot = null!;
    private TextBlock _updateStatus = null!;
    private Button _updateButton = null!;
    private Button _diagnosticsButton = null!;

    private TextBox _logView = null!;

    private static readonly string[] DayNames = { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };

    private const string DndSilentLabel = "Silent - no beep, the toast still shows";
    private const string DndAllLabel = "Completely quiet - no beep and no toast";

    public SettingsWindow(MonitoringService service, Log log)
    {
        InitializeComponent();
        _service = service;
        _log = log;
        _config = ConfigStore.Load();
        _bootInitial = SafeBootTaskExists();

        BuildPlugsTab();
        BuildShutdownTab();
        BuildAlertsTab();
        BuildGeneralTab();
        BuildLogsTab();

        _logTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _logTimer.Tick += (_, _) => RefreshLog();
        _logTimer.Start();
        _service.UpdateChecked += OnUpdateChecked;
        Closed += (_, _) =>
        {
            _logTimer.Stop();
            _service.UpdateChecked -= OnUpdateChecked;
        };
        Loaded += (_, _) => RefreshLog();
    }

    private void OnUpdateChecked(object? sender, UpdateResult result)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (IsLoaded)
                _updateStatus.Text = result.StatusLine;
        });
    }

    private static bool SafeBootTaskExists()
    {
        try
        {
            return ScheduledTasks.BootTaskExists();
        }
        catch (Exception)
        {
            return false;
        }
    }

    // -- layout helpers ------------------------------------------------------ #

    private static FormBuilder Section(Panel parent, string title, string? subtitle = null)
    {
        var stack = new StackPanel { Margin = new Thickness(14) };
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
        });
        if (!string.IsNullOrEmpty(subtitle))
        {
            stack.Children.Add(new TextBlock
            {
                Text = subtitle,
                Foreground = new SolidColorBrush(Color.FromRgb(0x4B, 0x55, 0x63)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 6),
            });
        }

        var form = new FormBuilder();
        stack.Children.Add(form.Grid);

        parent.Children.Add(new Border
        {
            Background = Brushes.White,
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(10, 0, 10, 10),
            Padding = new Thickness(2),
            Child = stack,
        });
        return form;
    }

    private static StackPanel Panel() => new() { Margin = new Thickness(0, 6, 0, 6) };

    private void AddTab(string header, UIElement content) =>
        Tabs.Items.Add(new TabItem
        {
            Header = $"  {header}  ",
            Content = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = content,
            },
        });

    // -- plugs --------------------------------------------------------------- #

    private void BuildPlugsTab()
    {
        var panel = Panel();
        var box = Section(panel, "Mains sensors",
            "An outage is declared only when every sensor below stops answering. " +
            "A sensor can be a smart plug, the router, a NAS - anything that loses " +
            "power with the mains. Never add a device on the UPS output: it stays " +
            "alive during an outage and would hide it.\n\n" +
            "Test a smart plug by cutting power to the plug itself, not by switching " +
            "it off in its app - the plug stays online then, so it cannot see a mains loss.");

        // Scan sits on the address row: that is where you decide which device to
        // watch, so the list should open from there instead of from a section
        // further down the page.
        _host = new TextBox
        {
            Text = _config.Plug.Host,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(6, 4, 6, 4),
        };
        var addressRow = new Grid();
        addressRow.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(1, GridUnitType.Star),
        });
        addressRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        addressRow.Children.Add(_host);
        var scan = Button("Scan network...", FindDevice, 8);
        Grid.SetColumn(scan, 1);
        addressRow.Children.Add(scan);
        box.Add("Initial address (IP or hostname)", addressRow,
            "Type the address, or press Scan network to list every device on this " +
            "network with its DNS name, hardware address and reply, then pick the " +
            "sensor that loses power with the mains. UPSGuard reads the MAC once and " +
            "follows it, so a new DHCP address is not an outage.");
        _name = box.Entry("Name", PrimaryName(),
            "What is this sensor? For example: 16A plug, router, NAS.");
        _extra = box.Entry("More sensors (comma separated)",
            string.Join(", ", _config.Plug.ExtraHosts));

        // The names table is managed with a few buttons underneath.
        var namesWrap = new StackPanel();
        _names = new ListView { MinHeight = 110, MaxHeight = 180 };
        var view = new GridView();
        view.Columns.Add(new GridViewColumn
        {
            Header = "#", Width = 34,
            DisplayMemberBinding = new System.Windows.Data.Binding(nameof(PlugNameRow.Number)),
        });
        view.Columns.Add(new GridViewColumn
        {
            Header = "Name", Width = 180,
            DisplayMemberBinding = new System.Windows.Data.Binding(nameof(PlugNameRow.Name)),
        });
        view.Columns.Add(new GridViewColumn
        {
            Header = "Address", Width = 140,
            DisplayMemberBinding = new System.Windows.Data.Binding(nameof(PlugNameRow.Host)),
        });
        view.Columns.Add(new GridViewColumn
        {
            Header = "Hardware (MAC)", Width = 160,
            DisplayMemberBinding = new System.Windows.Data.Binding(nameof(PlugNameRow.Mac)),
        });
        _names.View = view;
        _names.ItemsSource = _nameRows;
        _names.MouseDoubleClick += (_, _) => RenameSelected();
        namesWrap.Children.Add(_names);

        var nameButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 6, 0, 0),
        };
        nameButtons.Children.Add(Button("Rename...", RenameSelected));
        nameButtons.Children.Add(Button("Clear name", ClearSelected, 8));
        nameButtons.Children.Add(Button("Refresh list", () => FillNames(keep: true), 8));
        namesWrap.Children.Add(nameButtons);
        namesWrap.Children.Add(new TextBlock
        {
            Text = "Names follow the sensor's MAC, not its IP, so a router reboot that " +
                   "changes the address keeps the name.",
            Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80)),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
        });
        box.Full(namesWrap);

        // MAC is learned from the initial address, then used to follow the device.
        _mac = new TextBox
        {
            Text = _config.Plug.Mac ?? "",
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(6, 4, 6, 4),
        };
        var macRow = new Grid();
        macRow.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(1, GridUnitType.Star),
        });
        macRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        macRow.Children.Add(_mac);
        var detect = Button("Detect MAC", DetectMac, 8);
        Grid.SetColumn(detect, 1);
        macRow.Children.Add(detect);
        box.Add("Hardware address (MAC)", macRow,
            "Read automatically from the initial address. Monitoring follows this MAC, " +
            "so the router can hand out a new IP without triggering an outage.");

        _trackByMac = box.Check("Follow this sensor if its IP changes",
            _config.Plug.TrackByMac,
            "Recommended. The MAC stays the same even when DHCP gives a new address.");
        _timeout = box.Spin("Probe timeout", _config.Plug.TimeoutSeconds, "seconds");
        _ping = box.Check("Also ping the sensors (ICMP)", _config.Plug.PingEnabled);

        _macLearnedFor = ProbeClient.NormaliseMac(_mac.Text) is not null
            ? _config.Plug.Host.Trim()
            : "";
        _host.TextChanged += (_, _) => FillNames(keep: true);
        _host.LostFocus += async (_, _) => await AutoLearnMacAsync();
        _extra.TextChanged += (_, _) => FillNames(keep: true);
        _name.TextChanged += (_, _) => SyncPrimaryRow();
        _mac.TextChanged += (_, _) =>
        {
            // A hand-typed MAC is the user's choice; do not overwrite it.
            if (ProbeClient.NormaliseMac(_mac.Text) is not null)
                _macLearnedFor = _host.Text.Trim();
        };

        var check = Section(panel, "Connection test");
        _checkStatus = new TextBlock
        {
            Text = "Not checked yet.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 8),
        };
        check.Full(_checkStatus);
        _checkButton = Button("Check sensors now", CheckNow);
        check.Full(_checkButton);

        FillNames(keep: false);
        AddTab("Sensors", panel);
    }

    /// <summary>The name currently saved for the primary sensor.</summary>
    private string PrimaryName()
    {
        var host = _config.Plug.Host.Trim();
        if (host.Length == 0)
            return "";
        var mac = ProbeClient.NormaliseMac(_config.Plug.Mac)
                  ?? ProbeClient.NormaliseMac(_config.Plug.Macs.GetValueOrDefault(host));
        if (mac is not null && _config.Plug.Labels.TryGetValue(mac, out var byMac))
            return byMac;
        return _config.Plug.Labels.TryGetValue(host, out var byHost) ? byHost : "";
    }

    /// <summary>Keep the primary row in the table in step with the Name field.</summary>
    private void SyncPrimaryRow()
    {
        if (_name is null || _nameRows.Count == 0)
            return;
        var host = _host.Text.Trim();
        var row = _nameRows.FirstOrDefault(candidate =>
            string.Equals(candidate.Host, host, StringComparison.OrdinalIgnoreCase));
        if (row is not null)
            row.Name = _name.Text[..Math.Min(32, _name.Text.Length)];
    }

    private static Button Button(string text, Action action, double leftMargin = 0)
    {
        var button = new Button
        {
            Content = text,
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(leftMargin, 0, 0, 0),
        };
        button.Click += (_, _) => action();
        return button;
    }

    private List<string> CurrentHosts()
    {
        var hosts = new List<string>();
        var primary = _host.Text.Trim();
        if (primary.Length > 0)
            hosts.Add(primary);
        foreach (var part in _extra.Text.Split(','))
        {
            var host = part.Trim();
            if (host.Length > 0 && !hosts.Contains(host, StringComparer.OrdinalIgnoreCase))
                hosts.Add(host);
        }
        return hosts;
    }

    private string MacFor(string host)
    {
        var mac = _config.Plug.Macs.GetValueOrDefault(host);
        if (string.IsNullOrEmpty(mac) &&
            string.Equals(host, _host.Text.Trim(), StringComparison.OrdinalIgnoreCase))
            mac = _mac.Text;
        return ProbeClient.NormaliseMac(mac) ?? "";
    }

    private string LabelFor(string host, string mac)
    {
        var labels = _config.Plug.Labels;
        if (mac.Length > 0 && labels.TryGetValue(mac, out var byMac) && byMac.Length > 0)
            return byMac;
        return labels.TryGetValue(host, out var byHost) ? byHost : "";
    }

    private void FillNames(bool keep)
    {
        if (_names is null)
            return;
        var previous = keep
            ? _nameRows.ToDictionary(row => row.Host, row => row.Name, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        _nameRows.Clear();
        var number = 1;
        var primary = _host.Text.Trim();
        foreach (var host in CurrentHosts())
        {
            var mac = MacFor(host);
            var name = string.Equals(host, primary, StringComparison.OrdinalIgnoreCase)
                ? _name?.Text ?? LabelFor(host, mac)
                : previous.TryGetValue(host, out var kept) ? kept : LabelFor(host, mac);
            _nameRows.Add(new PlugNameRow
            {
                Number = number++,
                Host = host,
                Mac = mac,
                Name = name,
            });
        }
    }

    private void RenameSelected()
    {
        if (_names.SelectedItem is not PlugNameRow row)
        {
            MessageBox.Show(this, "Select a sensor in the list first.", "Pick a sensor",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var value = TextPrompt.Ask(this, "Name this sensor",
            $"What should {row.Host} be called?", row.Name);
        if (value is null)
            return;
        row.Name = value[..Math.Min(32, value.Length)];
        if (string.Equals(row.Host, _host.Text.Trim(), StringComparison.OrdinalIgnoreCase))
            _name.Text = row.Name;
    }

    private void ClearSelected()
    {
        if (_names.SelectedItem is not PlugNameRow row)
            return;
        row.Name = "";
        if (string.Equals(row.Host, _host.Text.Trim(), StringComparison.OrdinalIgnoreCase))
            _name.Text = "";
    }

    /// <summary>Manual button: read the MAC now and report the result.</summary>
    private void DetectMac() => _ = LearnMacAsync(_host.Text.Trim(), announce: true);

    /// <summary>
    /// Runs when the address field loses focus. A new or changed address gets its
    /// MAC read automatically, so the user does not have to remember a button.
    /// </summary>
    private async Task AutoLearnMacAsync()
    {
        if (!IsLoaded || _macBusy)
            return;
        var host = _host.Text.Trim();
        if (host.Length == 0)
            return;
        var current = ProbeClient.NormaliseMac(_mac.Text);
        if (current is not null &&
            string.Equals(host, _macLearnedFor, StringComparison.OrdinalIgnoreCase))
            return;
        await LearnMacAsync(host, announce: false);
    }

    /// <summary>Ask the device for its MAC and store it for IP-independent tracking.</summary>
    private async Task LearnMacAsync(string host, bool announce)
    {
        if (host.Length == 0)
        {
            if (announce)
            {
                MessageBox.Show(this, "Enter the sensor's initial IP address first.",
                    "No address", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            return;
        }
        if (_macBusy)
            return;

        _macBusy = true;
        if (_checkButton is not null)
            _checkButton.IsEnabled = false;
        _checkStatus.Text = $"Reading the MAC from {host} ...";
        try
        {
            var timeout = Math.Clamp(ParseDouble(_timeout.Text, 1.5), 0.5, 10);
            var ping = _ping.IsChecked == true;
            var result = await new ProbeClient().ProbeHostAsync(
                host, _config.Plug.Ports, timeout, ping);
            var learned = ProbeClient.NormaliseMac(result.Mac);
            if (learned is not null)
            {
                _mac.Text = learned;
                _macLearnedFor = host;
                _config.Plug.Macs[host] = learned;
                _checkStatus.Text = $"Learned {learned} from {host}. " +
                                    "Monitoring will follow this MAC from now on.";
                FillNames(keep: true);
            }
            else if (result.Reachable)
            {
                _checkStatus.Text = $"Reached {host} but could not read its MAC. " +
                                    "Enter it manually from the device's admin page.";
            }
            else
            {
                _checkStatus.Text = $"Could not reach {host}: {result.Describe()}. " +
                                    "Check the address and that this PC is on the same LAN.";
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not read the MAC from {host}: {ex.Message}");
            _checkStatus.Text = $"Could not read the MAC: {ex.Message}";
        }
        finally
        {
            _macBusy = false;
            if (_checkButton is not null)
                _checkButton.IsEnabled = true;
        }
    }

    /// <summary>Open the network radar and fill the form from the chosen device.</summary>
    private void FindDevice()
    {
        var dialog = new DeviceFinderWindow(this, _config.Plug);
        if (dialog.ShowDialog() != true || dialog.Selected is not { } device)
            return;

        _host.Text = device.Host;
        var mac = ProbeClient.NormaliseMac(device.Mac);
        if (mac is not null)
        {
            _mac.Text = mac;
            _macLearnedFor = device.Host;
            _config.Plug.Macs[device.Host] = mac;
            _trackByMac.IsChecked = true;
        }

        if (_name.Text.Trim().Length == 0)
        {
            var label = mac is not null && _config.Plug.Labels.TryGetValue(mac, out var saved)
                ? saved
                : device.DnsName ?? "";
            if (label.Length > 0)
                _name.Text = label;
        }

        FillNames(keep: true);
        _checkStatus.Text = $"Selected {device.Host}" +
            (string.IsNullOrEmpty(device.DnsName) ? "" : $" ({device.DnsName})") +
            (mac is null ? "" : $", hardware {mac}") +
            ". Press Save to watch this device.";
    }

    private void CheckNow()
    {
        _checkButton.IsEnabled = false;
        _checkStatus.Text = "Probing ...";

        var hosts = CurrentHosts();
        var timeout = Math.Clamp(ParseDouble(_timeout.Text, 1.5), 0.5, 10);
        var ping = _ping.IsChecked == true;
        var mac = _mac.Text.Trim();

        _ = Task.Run(async () =>
        {
            string text;
            GroupResult? group = null;
            try
            {
                var labels = _nameRows
                    .Where(row => row.Name.Trim().Length > 0)
                    .ToDictionary(row => row.Mac.Length > 0 ? row.Mac : row.Host,
                        row => row.Name.Trim(), StringComparer.OrdinalIgnoreCase);
                var macs = _nameRows
                    .Where(row => row.Mac.Length > 0)
                    .ToDictionary(row => row.Host, row => row.Mac,
                        StringComparer.OrdinalIgnoreCase);

                group = await new ProbeClient().ProbeGroupAsync(
                    hosts, _config.Plug.Ports, timeout, ping, macs, mac, labels,
                    detailed: true).ConfigureAwait(false);
                text = (group.Reachable
                           ? "ONLINE - mains power present\n"
                           : "DOWN - mains power lost\n") +
                       string.Join("\n",
                           group.Results.Select(result =>
                               $"{group.NameFor(result)} ({result.Host}): {result.Describe()}  " +
                               $"[{result.ElapsedMs} ms]"));
            }
            catch (Exception ex)
            {
                text = $"Probe failed: {ex.Message}";
            }

            await Dispatcher.InvokeAsync(() =>
            {
                if (group is not null)
                {
                    foreach (var result in group.Results)
                    {
                        var learned = ProbeClient.NormaliseMac(result.Mac);
                        if (result.Host.Length > 0 && learned is not null)
                            _config.Plug.Macs[result.Host] = learned;
                    }
                    var primaryHost = _host.Text.Trim();
                    var primaryResult = group.Results.FirstOrDefault(result =>
                        string.Equals(result.Host, primaryHost, StringComparison.OrdinalIgnoreCase));
                    var primaryMac = ProbeClient.NormaliseMac(primaryResult?.Mac);
                    if (primaryMac is not null && _mac.Text.Trim().Length == 0)
                    {
                        _mac.Text = primaryMac;
                        _macLearnedFor = primaryHost;
                    }
                    FillNames(keep: true);
                }
                _checkStatus.Text = text;
                _checkButton.IsEnabled = true;
            });
        });
    }

    // -- shutdown ------------------------------------------------------------ #

    private void BuildShutdownTab()
    {
        var panel = Panel();
        var timer = Section(panel, "Automatic shutdown");
        _timer = timer.Check("Power the PC down after an outage",
            _service.TimerEnabled, "Off = still alerts, never powers off");
        _delayMinutes = timer.Spin("Wait before shutting down",
            Math.Max(1, (int)(_config.Shutdown.DelaySeconds / 60)), "minutes");
        _mode = timer.Combo("What to do", _config.Shutdown.Mode,
            "shutdown", "sleep", "hibernate");
        _restore = timer.Check("Cancel if power comes back", _config.Shutdown.CancelOnRestore);
        _force = timer.Check("Force-close applications", _config.Shutdown.Force,
            "Apps get no chance to save");
        _dryRun = timer.Check("Dry run (practice only, never powers off)", _config.DryRun);
        _comment = timer.Entry("Message shown to Windows", _config.Shutdown.Comment);

        var commands = Section(panel, "Commands to run before power-off (optional)",
            "One command per line. Useful for unmounting drives or stopping a VM.");
        _commands = new TextBox
        {
            AcceptsReturn = true,
            Height = 90,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Text = string.Join(Environment.NewLine, _config.Shutdown.PreShutdownCommands),
        };
        commands.Full(_commands);

        var detect = Section(panel, "Detection",
            "How forgiving UPSGuard is before it believes the power is really out.");
        _poll = detect.Spin("Check every", _config.Detection.PollIntervalSeconds, "seconds");
        _threshold = detect.Spin("Failed checks before warning",
            _config.Detection.FailureThreshold);
        _confirm = detect.Spin("Re-check after", _config.Detection.ConfirmRecheckSeconds, "seconds");
        _policy = detect.Combo("If the whole network is down",
            _config.Detection.NetworkDownPolicy, "shutdown", "ignore");
        _lanGrace = detect.Spin("Wait while the whole LAN is down",
            _config.Detection.LanDownGraceSeconds, "seconds (0 = off)");
        _snooze = detect.Spin("Quiet time after Cancel",
            _config.Detection.CancelSnoozeSeconds, "seconds (0 = off)");
        _partial = detect.Spin("Warn if one plug stays missing",
            _config.Detection.PartialAlertSeconds, "seconds (0 = off)");

        AddTab("Shutdown", panel);
    }

    // -- alerts -------------------------------------------------------------- #

    private void BuildAlertsTab()
    {
        var panel = Panel();
        var desktop = Section(panel, "On this PC");
        _overlay = desktop.Check("Full-screen warning", _config.Notify.DesktopOverlay);
        _beep = desktop.Spin("Beep for", _config.Notify.BeepSeconds, "seconds");
        _repeat = desktop.Spin("Repeat reminder every",
            Math.Max(0, (int)(_config.Notify.RepeatEverySeconds / 60)), "minutes (0 = never)");
        _announceStartup = desktop.Check("Tell me on Telegram when the PC starts",
            _config.Notify.AnnounceStartup);
        _announceShutdown = desktop.Check(
            "Tell me on Telegram just before it powers off",
            _config.Notify.AnnounceShutdown,
            "This is the message that proves it really went down");
        _announceSessionEnd = desktop.Check(
            "Also report Windows shutdowns, restarts and logoff",
            _config.Notify.AnnounceSessionEnd,
            "Catches Start-menu shutdowns and Windows Update, not only UPSGuard's own");

        var dnd = _config.Notify.Dnd;
        var dndBox = Section(panel, "Alarm DND (this PC)",
            "Silences the loud local alarm. Telegram alerts are never affected.");
        _dndOn = dndBox.Check("Use quiet hours on a schedule", dnd.Enabled);
        _dndStart = dndBox.Entry("Quiet from (HH:MM)", dnd.Start);
        _dndEnd = dndBox.Entry("Until (HH:MM)", dnd.End);

        var days = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 6) };
        days.Children.Add(new TextBlock
        {
            Text = "Days",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        });
        var selectedDays = QuietHours.ParseDays(dnd.Days);
        for (var i = 0; i < DayNames.Length; i++)
        {
            var box = new CheckBox
            {
                Content = DayNames[i],
                IsChecked = selectedDays.Count == 0 || selectedDays.Contains(i),
                Margin = new Thickness(0, 0, 8, 0),
            };
            _dayBoxes[i] = box;
            days.Children.Add(box);
        }
        dndBox.Full(days);

        _dndMode = dndBox.Combo("During quiet hours",
            dnd.Mode == QuietHours.ModeAll ? DndAllLabel : DndSilentLabel,
            DndSilentLabel, DndAllLabel);
        _dndKeep = dndBox.Check("Still beep if the power actually fails",
            dnd.KeepCritical, "Leave this off for total silence during quiet hours");

        var muteButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        muteButtons.Children.Add(Button("Silence 1 hour", () => MuteNow(60)));
        muteButtons.Children.Add(Button("Silence 4 hours", () => MuteNow(240), 6));
        muteButtons.Children.Add(Button("Until I turn it back on", () => MuteNow(0), 6));
        muteButtons.Children.Add(Button("Alarm back on", UnmuteNow, 6));
        dndBox.Full(muteButtons);

        _dndStatus = new TextBlock
        {
            Text = QuietHours.StatusText(dnd),
            Foreground = new SolidColorBrush(Color.FromRgb(0x4B, 0x55, 0x63)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
        };
        dndBox.Full(_dndStatus);

        var telegram = _config.Notify.Channels.Telegram;
        var tg = Section(panel, "Telegram (alerts + remote control)",
            "Send /menu to the bot for buttons. Only the owner id below may command it.");
        _tgOn = tg.Check("Enable Telegram", telegram.Enabled);
        _tgToken = tg.SecretEntry("Bot token", telegram.BotToken,
            "Hidden by default. Press Show to reveal it.");
        _tgChat = tg.Entry("Chat id (where alerts go)", telegram.ChatId);
        _tgOwner = tg.Entry("Owner id (only this account may control)", telegram.OwnerId);
        _tgCancel = tg.Check("Allow cancel from the phone (button and /cancel)",
            telegram.AllowCancel);
        _tgExec = tg.SecretEntry("Exec password (/run)", telegram.ExecPassword,
            "Empty disables /run. You send it once per session on the bot.");
        _tgExecAdmin = tg.SecretEntry("Admin exec password (/run admin)",
            telegram.ExecAdminPassword,
            "Optional. Only works while UPSGuard itself runs elevated.");

        var peopleLabel = new TextBlock
        {
            Text = "Other people (optional)",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 10, 0, 0),
        };
        tg.Full(peopleLabel);
        _users = new UserEditor(telegram, () => SecretValue(_tgToken)) { Height = 170 };
        tg.Full(_users);
        tg.Full(new TextBlock
        {
            Text = "The chat id and owner id above are the owner and always have every " +
                   "right. Everyone else starts from a preset here and can be tuned " +
                   "under Edit rights, or from the bot with /users.",
            Foreground = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80)),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
        });

        var ntfy = _config.Notify.Channels.Ntfy;
        var ntfyBox = Section(panel, "ntfy.sh (phone push)");
        _ntfyOn = ntfyBox.Check("Enable ntfy", ntfy.Enabled);
        _ntfyServer = ntfyBox.Entry("Server", ntfy.Server);
        _ntfyTopic = ntfyBox.Entry("Topic", ntfy.Topic);

        var webhook = _config.Notify.Channels.Webhook;
        var hook = Section(panel, "Webhook (Discord, Slack, Home Assistant)");
        _hookOn = hook.Check("Enable webhook", webhook.Enabled);
        _hookUrl = hook.Entry("URL", webhook.Url);
        _hookFormat = hook.Combo("Payload", webhook.Format, "discord", "slack", "json");

        var mail = _config.Notify.Channels.Email;
        var mailBox = Section(panel, "Email (SMTP)");
        _mailOn = mailBox.Check("Enable email", mail.Enabled);
        _mailHost = mailBox.Entry("SMTP server", mail.Host);
        _mailPort = mailBox.Spin("Port", mail.Port);
        _mailTls = mailBox.Check("Use STARTTLS", mail.StartTls);
        _mailUser = mailBox.Entry("Username", mail.Username);
        _mailPass = mailBox.SecretEntry("Password / app password", mail.Password);
        _mailFrom = mailBox.Entry("From address", mail.From);
        _mailTo = mailBox.Entry("To address", mail.To);

        AddTab("Alerts", panel);
    }

    private void MuteNow(double minutes)
    {
        QuietHours.Mute(minutes, QuietHours.ModeSilent);
        RefreshDndStatus();
    }

    private void UnmuteNow()
    {
        QuietHours.Clear();
        RefreshDndStatus();
    }

    private void RefreshDndStatus() =>
        _dndStatus.Text = QuietHours.StatusText(DndValues());

    private DndConfig DndValues()
    {
        var days = new List<int>();
        for (var i = 0; i < _dayBoxes.Length; i++)
        {
            if (_dayBoxes[i].IsChecked == true)
                days.Add(i);
        }
        var start = QuietHours.ParseHhmm(_dndStart.Text, 22 * 60);
        var end = QuietHours.ParseHhmm(_dndEnd.Text, 7 * 60);
        return new DndConfig
        {
            Enabled = _dndOn.IsChecked == true,
            Start = QuietHours.FormatHhmm(start),
            End = QuietHours.FormatHhmm(end),
            Days = days.Count == 7 ? new List<int>() : days,
            Mode = (string)_dndMode.SelectedItem == DndSilentLabel
                ? QuietHours.ModeSilent
                : QuietHours.ModeAll,
            KeepCritical = _dndKeep.IsChecked == true,
        };
    }

    // -- general ------------------------------------------------------------- #

    private void BuildGeneralTab()
    {
        var panel = Panel();
        var app = Section(panel, "Application");
        _autostart = app.Check("Start UPSGuard with Windows", Autostart.IsEnabled());
        _logLevel = app.Combo("Log detail", _config.Logging.Level.ToUpperInvariant() switch
        {
            "WARNING" => "WARNING",
            var value => value.Length > 0 ? value : "INFO",
        }, "DEBUG", "INFO", "WARNING", "ERROR");
        _boot = app.Check("Watch before sign-in (boot monitor, needs administrator)",
            _bootInitial);

        var updates = Section(panel, "Updates",
            "UPSGuard checks the GitHub release page once a day. It never downloads " +
            "or installs an update by itself - you get a link to the release.");
        _updateStatus = new TextBlock
        {
            Text = _service.Updates.StatusLine,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0x4B, 0x55, 0x63)),
        };
        updates.Full(_updateStatus);
        var updateButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 6, 0, 0),
        };
        _updateButton = Button("Check now", CheckUpdatesNow);
        updateButtons.Children.Add(_updateButton);
        updateButtons.Children.Add(Button("Open release page", OpenReleasePage, 8));
        updates.Full(updateButtons);

        var support = Section(panel, "Support",
            "A diagnostics bundle contains a summary, a fresh sensor check, the last " +
            "400 log lines and config.json with every token, password, webhook URL " +
            "and chat id masked. Attach the ZIP to a GitHub issue.");
        _diagnosticsButton = Button("Save diagnostics bundle...", SaveDiagnostics);
        var supportButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 6, 0, 0),
        };
        supportButtons.Children.Add(_diagnosticsButton);
        support.Full(supportButtons);

        var info = Section(panel, "Where things live");
        info.Full(new TextBlock
        {
            Text = $"Data folder:\n{AppPaths.DataDir}",
            TextWrapping = TextWrapping.Wrap,
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        buttons.Children.Add(Button("Open data folder", () => OpenPath(AppPaths.DataDir)));
        buttons.Children.Add(Button("Open log folder", () => OpenPath(AppPaths.LogDir), 8));
        info.Full(buttons);

        AddTab("General", panel);
    }

    private async void CheckUpdatesNow()
    {
        _updateButton.IsEnabled = false;
        _updateStatus.Text = "Checking the GitHub release page...";
        try
        {
            var result = await _service.CheckForUpdatesAsync();
            _updateStatus.Text = result.StatusLine;
            if (result.IsUpdateAvailable)
            {
                var open = MessageBox.Show(this,
                    $"UPSGuard v{result.LatestVersion} is available (you have v{result.CurrentVersion}).\n\n" +
                    "Open the release page to download the installer? Your settings are kept.",
                    "UPSGuard update", MessageBoxButton.YesNo, MessageBoxImage.Information);
                if (open == MessageBoxResult.Yes)
                    OpenReleasePage();
            }
        }
        catch (Exception ex)
        {
            _updateStatus.Text = $"Could not check for updates: {ex.Message}";
        }
        finally
        {
            _updateButton.IsEnabled = true;
        }
    }

    private void OpenReleasePage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(
                _service.Updates.Release?.Url is { Length: > 0 } url ? url : UpdateChecker.ReleasesUrl)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Could not open the browser",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void SaveDiagnostics()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Save UPSGuard diagnostics",
            FileName = DiagnosticsBundle.DefaultFileName(),
            InitialDirectory = DiagnosticsBundle.DefaultFolder(),
            DefaultExt = ".zip",
            Filter = "Zip archive (*.zip)|*.zip",
            AddExtension = true,
            OverwritePrompt = true,
        };
        if (dialog.ShowDialog(this) != true)
            return;

        _diagnosticsButton.IsEnabled = false;
        try
        {
            var path = await DiagnosticsBundle.CreateAsync(_config, _log, dialog.FileName);
            var open = MessageBox.Show(this,
                $"Diagnostics saved to:\n{path}\n\n" +
                "Attach this ZIP to a GitHub issue. Secrets are masked.\n\nOpen the folder now?",
                "Diagnostics ready", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (open == MessageBoxResult.Yes)
            {
                Process.Start(new ProcessStartInfo("explorer.exe",
                    $"/select,\"{path}\"") { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            _log.Error("Could not build the diagnostics bundle", ex);
            MessageBox.Show(this, ex.Message, "Diagnostics failed",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _diagnosticsButton.IsEnabled = true;
        }
    }

    private void OpenPath(string target)
    {
        try
        {
            if (Directory.Exists(target))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{target}\"")
                {
                    UseShellExecute = true,
                });
                return;
            }
            if (!File.Exists(target))
            {
                MessageBox.Show(this, $"{target} does not exist yet.", "Not found",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            // Open the raw JSON in Notepad instead of relying on the .json
            // file association, which may be unset or point at a browser.
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{target}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Could not open",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // -- logs ---------------------------------------------------------------- #

    private void BuildLogsTab()
    {
        var panel = Panel();
        _logView = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            TextWrapping = TextWrapping.NoWrap,
            Height = 480,
        };
        var refresh = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        refresh.Children.Add(Button("Refresh", RefreshLog));
        refresh.Children.Add(Button("Open log folder", () => OpenPath(AppPaths.LogDir), 8));
        panel.Children.Add(_logView);
        panel.Children.Add(refresh);
        AddTab("Logs", panel);
    }

    private void RefreshLog()
    {
        try
        {
            if (!File.Exists(AppPaths.LogFile))
            {
                _logView.Text = "(no log file yet)";
                return;
            }
            using var stream = new FileStream(AppPaths.LogFile, FileMode.Open,
                FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var lines = new List<string>();
            while (reader.ReadLine() is { } line)
                lines.Add(line);
            var start = Math.Max(0, lines.Count - 400);
            _logView.Text = string.Join(Environment.NewLine, lines.Skip(start));
            _logView.ScrollToEnd();
        }
        catch (Exception ex)
        {
            _logView.Text = $"(could not read the log: {ex.Message})";
        }
    }

    // -- save ---------------------------------------------------------------- #

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        // If the address is new and the MAC is not known yet, learn it before
        // saving so the first save already enables IP-independent tracking.
        await AutoLearnMacAsync();

        var problem = Collect();
        if (problem is not null)
        {
            MessageBox.Show(this, problem, "Check these settings",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            ConfigStore.Save(_config);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Save failed",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        try
        {
            Autostart.SetEnabled(_autostart.IsChecked == true);
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not change autostart: {ex.Message}");
        }

        if ((_boot.IsChecked == true) != _bootInitial)
        {
            if (!QueueBootChange(_boot.IsChecked == true))
                _log.Warn("Could not queue the boot-monitor change");
        }

        try
        {
            _service.ApplyConfig(_config);
            _service.SetTimer(_timer.IsChecked == true);
            StatusText.Text = "Saved and applied just now.";
        }
        catch (Exception ex)
        {
            _log.Error("Could not apply settings live", ex);
            MessageBox.Show(this, $"Saved, but applying live failed:\n{ex.Message}\n\n" +
                                  "Restart UPSGuard.", "Saved",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            StatusText.Text = "Saved - restart to apply.";
        }
    }

    /// <summary>Returns a problem description, or null when the form is valid.</summary>
    private string? Collect()
    {
        _config.Plug.Host = _host.Text.Trim();
        _config.Plug.ExtraHosts = _extra.Text
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        FillNames(keep: true);
        var hostsNow = _nameRows.Select(row => row.Host).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var labels = new Dictionary<string, string>();
        foreach (var (key, value) in _config.Plug.Labels)
        {
            if (ProbeClient.NormaliseMac(key) is not null || hostsNow.Contains(key))
                labels[key] = value;
        }
        foreach (var row in _nameRows)
        {
            labels.Remove(row.Host);
            if (row.Mac.Length > 0)
                labels.Remove(row.Mac);
        }
        foreach (var row in _nameRows)
        {
            var name = row.Name.Trim();
            if (name.Length > 0)
                labels[row.Mac.Length > 0 ? row.Mac : row.Host] = name[..Math.Min(32, name.Length)];
        }
        _config.Plug.Labels = labels;
        _config.Plug.Macs = _nameRows
            .Where(row => row.Mac.Length > 0)
            .ToDictionary(row => row.Host, row => row.Mac);
        _config.Plug.Mac = ProbeClient.NormaliseMac(_mac.Text);
        _config.Plug.TrackByMac = _trackByMac.IsChecked == true;
        _config.Plug.TimeoutSeconds = Math.Clamp(ParseDouble(_timeout.Text, 1.5), 0.5, 10);
        _config.Plug.PingEnabled = _ping.IsChecked == true;

        _config.Detection.PollIntervalSeconds = Math.Max(2, ParseInt(_poll.Text, 10));
        _config.Detection.FailureThreshold = Math.Max(1, ParseInt(_threshold.Text, 3));
        _config.Detection.ConfirmRecheckSeconds = Math.Max(0, ParseInt(_confirm.Text, 8));
        _config.Detection.NetworkDownPolicy = (string)_policy.SelectedItem;
        _config.Detection.LanDownGraceSeconds = Math.Max(0, ParseInt(_lanGrace.Text, 120));
        _config.Detection.CancelSnoozeSeconds = Math.Max(0, ParseInt(_snooze.Text, 300));
        _config.Detection.PartialAlertSeconds = Math.Max(0, ParseInt(_partial.Text, 600));

        _config.Shutdown.DelaySeconds = Math.Max(1, ParseInt(_delayMinutes.Text, 10)) * 60.0;
        _config.Shutdown.Mode = (string)_mode.SelectedItem;
        _config.Shutdown.CancelOnRestore = _restore.IsChecked == true;
        _config.Shutdown.Force = _force.IsChecked == true;
        _config.Shutdown.Comment = _comment.Text.Trim();
        _config.Shutdown.PreShutdownCommands = _commands.Text
            .Split(new[] { "\r\n", "\n" }, StringSplitOptions.None)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToList();

        _config.Notify.DesktopOverlay = _overlay.IsChecked == true;
        _config.Notify.BeepSeconds = Math.Max(0, ParseInt(_beep.Text, 5));
        _config.Notify.RepeatEverySeconds = Math.Max(0, ParseInt(_repeat.Text, 3)) * 60.0;
        _config.Notify.AnnounceStartup = _announceStartup.IsChecked == true;
        _config.Notify.AnnounceShutdown = _announceShutdown.IsChecked == true;
        _config.Notify.AnnounceSessionEnd = _announceSessionEnd.IsChecked == true;
        _config.Notify.Dnd = DndValues();

        var telegram = _config.Notify.Channels.Telegram;
        telegram.Enabled = _tgOn.IsChecked == true;
        telegram.BotToken = SecretValue(_tgToken).Trim();
        telegram.ChatId = _tgChat.Text.Trim();
        telegram.OwnerId = _tgOwner.Text.Trim();
        telegram.AllowCancel = _tgCancel.IsChecked == true;
        telegram.ExecPassword = SecretValue(_tgExec);
        telegram.ExecAdminPassword = SecretValue(_tgExecAdmin);
        var (grants, names) = _users.Values();
        telegram.Users = grants.ToDictionary(
            pair => pair.Key,
            pair => System.Text.Json.JsonSerializer.SerializeToElement(pair.Value));
        telegram.AllowedUsers = new List<System.Text.Json.JsonElement>();
        telegram.Admins = new List<System.Text.Json.JsonElement>();
        foreach (var (id, name) in names)
            telegram.Names[id] = name;

        var ntfy = _config.Notify.Channels.Ntfy;
        ntfy.Enabled = _ntfyOn.IsChecked == true;
        ntfy.Server = string.IsNullOrWhiteSpace(_ntfyServer.Text)
            ? "https://ntfy.sh"
            : _ntfyServer.Text.Trim();
        ntfy.Topic = _ntfyTopic.Text.Trim();

        var webhook = _config.Notify.Channels.Webhook;
        webhook.Enabled = _hookOn.IsChecked == true;
        webhook.Url = _hookUrl.Text.Trim();
        webhook.Format = (string)_hookFormat.SelectedItem;

        var mail = _config.Notify.Channels.Email;
        mail.Enabled = _mailOn.IsChecked == true;
        mail.Host = _mailHost.Text.Trim();
        mail.Port = Math.Max(1, ParseInt(_mailPort.Text, 587));
        mail.StartTls = _mailTls.IsChecked == true;
        mail.Username = _mailUser.Text.Trim();
        mail.Password = SecretValue(_mailPass);
        mail.From = _mailFrom.Text.Trim();
        mail.To = _mailTo.Text.Trim();

        _config.Logging.Level = (string)_logLevel.SelectedItem;
        _config.DryRun = _dryRun.IsChecked == true;

        // -- validation ------------------------------------------------------ #
        if (_config.Plug.Host.Length == 0)
            return "Enter the primary sensor's initial address first.";
        if (telegram.Enabled)
        {
            if (telegram.BotToken.Length == 0)
                return "Telegram is enabled but the bot token is empty.";
            if (telegram.ChatId.Length == 0)
                return "Telegram is enabled but the chat id is empty.";
            if (telegram.OwnerId.Length == 0)
                return "Telegram needs an owner id, otherwise anyone who finds the bot " +
                       "could shut this PC down.";
            if (grants.Keys.Any(id => !id.All(char.IsAsciiDigit)))
                return "Every Telegram user id must be numeric (no @names).";
        }
        if (QuietHours.ParseHhmm(_dndStart.Text, -1) < 0)
            return "DND quiet hours: the from time must look like 22:00.";
        if (QuietHours.ParseHhmm(_dndEnd.Text, -1) < 0)
            return "DND quiet hours: the until time must look like 07:00.";
        if (mail.Enabled && (mail.Host.Length == 0 || mail.From.Length == 0 || mail.To.Length == 0))
            return "Email is enabled: fill in the SMTP server, from and to addresses.";
        return null;
    }

    private static string SecretValue(Grid secret)
    {
        if (secret.Tag is SecretPair pair)
            return pair.Value;
        return "";
    }

    private static int ParseInt(string text, int fallback) =>
        int.TryParse(text.Trim(), out var value) ? value : fallback;

    private static double ParseDouble(string text, double fallback) =>
        double.TryParse(text.Trim(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;

    // -- actions ------------------------------------------------------------- #

    private void TestAlert_Click(object sender, RoutedEventArgs e) =>
        _service.ShowTestOverlay(8);

    private void TestNotify_Click(object sender, RoutedEventArgs e)
    {
        var problem = Collect();
        if (problem is not null)
        {
            MessageBox.Show(this, problem, "Check these settings",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        TelegramClient? client = null;
        if (_config.Notify.Channels.Telegram.IsConfigured)
            client = new TelegramClient(_config.Notify.Channels.Telegram.BotToken);
        var dispatcher = new NotifyDispatcher(_config.Notify, client, _log);
        if (!dispatcher.HasChannels)
        {
            client?.Dispose();
            MessageBox.Show(this, "Enable Telegram, ntfy, a webhook or email first.",
                "No channels enabled", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        StatusText.Text = "Sending a test alert ...";
        _ = Task.Run(() =>
        {
            var alert = new Alert("UPSGuard test alert",
                $"UPSGuard settings are working on {Environment.MachineName}.", "info", "test");
            dispatcher.Send(alert, wait: true);
            Dispatcher.InvokeAsync(() =>
            {
                StatusText.Text = "Test alert sent.";
                client?.Dispose();
            });
        });
    }

    private bool QueueBootChange(bool install)
    {
        try
        {
            var exe = Environment.ProcessPath ?? Path.Combine(AppPaths.InstallDir, "UPSGuard.exe");
            var info = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = (install ? "--install-boot" : "--remove-boot") +
                            $" --data \"{AppPaths.DataDir}\"",
                UseShellExecute = true,
                Verb = "runas",
            };
            Process.Start(info);
            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;   // the user declined the UAC prompt
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not start the elevated helper: {ex.Message}");
            return false;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private sealed class PlugNameRow : INotifyPropertyChanged
    {
        public int Number { get; init; }
        public string Host { get; init; } = "";
        public string Mac { get; init; } = "";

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

        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
