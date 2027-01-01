using System.Globalization;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Core.Discovery;
using NetworkMonitor.Desktop.Controls;

namespace NetworkMonitor.Desktop.Views;

/// <summary>Everything about one device: identity, settings, readings, alerts and discovery.</summary>
public sealed class DevicePage : UserControl, ILive
{
    private readonly AppState _state;
    private readonly string _id;
    private readonly Action _back;
    private readonly PathIcon _icon = new() { Width = 38, Height = 38 };
    private readonly TextBlock _name = Ui.Text("", 22, bold: true), _status = Ui.Text("", 14), _identity = Ui.Text("", 12, Palette.Muted);
    private readonly TextBlock _message = Ui.Text("", 13, Palette.Accent);
    private readonly StackPanel _readings = new() { Spacing = 2 }, _rules = new() { Spacing = 6 }, _discovery = new() { Spacing = 6 };
    private readonly ContentControl _chart = new(), _allow = new();
    private readonly Dictionary<(string, string), TextBlock> _values = [];
    private readonly Border _approval;
    private static readonly (string Name, double Minutes)[] Ranges =
        [("Last hour", 60), ("Last 6 hours", 360), ("Last 24 hours", 1440), ("Last 7 days", 10080), ("Last 30 days", 43200), ("Last year", 525600)];
    private int _range;
    private HistoryChart? _history;
    private string _rulesShown = "";

    public DevicePage(AppState state, string id, Action back)
    {
        (_state, _id, _back) = (state, id, back);
        var web = Ui.Button("Open device web page", OpenWebPage);
        web.IsVisible = Device?.SettingsUrl is not null;
        var title = Ui.Column(_name, _status, _identity);
        title.Spacing = 1;
        var heading = new DockPanel { Margin = new(5, 0, 5, 8) };
        var back1 = Ui.Button("Back", back);
        var buttons = Ui.Row(Ui.Button("Event history", () => _state.OpenEvents?.Invoke(id)), web);
        DockPanel.SetDock(back1, Dock.Left);
        DockPanel.SetDock(buttons, Dock.Right);
        _icon.Margin = new(16, 0);
        DockPanel.SetDock(_icon, Dock.Left);
        heading.Children.AddRange([back1, _icon, buttons, title]);

        var settings = new ContentControl();
        var left = Ui.Column(Ui.Card(settings, "Settings"), Ui.Card(_discovery, "Discover connected devices"));
        var right = Ui.Column(Ui.Card(_readings, "Readings"), Ui.Card(_chart, "History"), Ui.Card(_rules, "Alerts for this device"));
        left.Spacing = right.Spacing = 0;
        var grid = new Grid { ColumnDefinitions = new("400,*") };
        Grid.SetColumn(right, 1);
        grid.Children.AddRange([left, right]);

        _message.Margin = new(8, 0, 8, 6);
        var page = new DockPanel();
        var approve = Ui.Row(Ui.Text("Discovery found this device by itself. It is not monitored until an engineer approves it.", 13), Ui.Button("Approve", async () =>
            await AppState.Try(async () =>
            {
                await _state.Client.ApproveDeviceAsync(id);
                Report("The device is approved. Monitoring starts within a few seconds.");
            }, Report), primary: true));
        approve.Children[1].IsVisible = CanEdit;
        _approval = Ui.Card(approve);
        DockPanel.SetDock(_approval, Dock.Top);
        DockPanel.SetDock(heading, Dock.Top);
        DockPanel.SetDock(_message, Dock.Top);
        page.Children.AddRange([heading, _message, _approval, new ScrollViewer { Content = grid }]);
        Content = page;

        BuildDiscovery();
        Refresh();
        _ = AppState.Try(async () => settings.Content = SettingsForm(await _state.Client.GetSettingsAsync(id)), Report);
    }

    public string DeviceId => _id;
    private DeviceStatus? Device => _state.Devices.GetValueOrDefault(_id);
    private bool CanEdit => _state.Role >= Role.Engineer;
    public void Report(string message) => _message.Text = message;

    private async void OpenWebPage()
    {
        if (!Uri.TryCreate(Device?.SettingsUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            Report("This device's web address is not valid.");
        else if (TopLevel.GetTopLevel(this) is { } top) await top.Launcher.LaunchUriAsync(uri);
    }

    public void Refresh()
    {
        if (Device is not { } d)
        {
            Report("This device no longer exists.");
            return;
        }
        _icon.Data = _state.Icon(d.Icon);
        _icon.Foreground = _status.Foreground = _state.StatusBrush(d);
        _name.Text = d.Name;
        _status.Text = _state.StatusText(d) + (d.Connected == false && d.LastSeen is { } seen ? $", last seen {Ui.Age(seen)}" : "")
            + (d.LastError is { } error ? $". {error}" : "");
        var detected = _state.Config.DeviceTypes.FirstOrDefault(t => t.Id == d.DetectedType)?.Name;
        _identity.Text = string.Join("   ", new[]
        {
            detected is null ? null : $"Recognised over SNMP as {detected}",
            d.DetectedType is not null && d.DetectedType != d.Type ? $"but configured as {_state.TypeOf(d)?.Name}" : null,
            d.Identity?.SysDescr ?? d.Attributes.GetValueOrDefault("description"), d.Address,
        }.Where(t => !string.IsNullOrWhiteSpace(t)));
        _approval.IsVisible = AppState.AwaitsApproval(d);
        RefreshReadings(d);
        RefreshRules(d);
        _history?.Refresh();
    }

    private void RefreshReadings(DeviceStatus d)
    {
        var keys = d.Values.Select(v => (v.Metric, v.Instance)).ToList();
        if (_values.Count == 0 || !keys.All(_values.ContainsKey))
        {
            _readings.Children.Clear();
            _values.Clear();
            foreach (var v in d.Values.Take(300))
            {
                var name = _state.Metric(d, v.Metric)?.Name ?? v.Metric;
                var line = new Grid { ColumnDefinitions = new("*,130,Auto,Auto") };
                var value = _values[(v.Metric, v.Instance)] = Ui.Text("", 13, bold: true);
                var history = Ui.Button("History", () => ShowHistory(v.Metric));
                var alert = Ui.Button("Add alert", () => OpenAlert(new(_id) { Reading = v }));
                alert.IsVisible = CanEdit;
                Control[] cells = [Ui.Text($"{name} {v.Instance}".Trim(), 13, Palette.Muted), value, history, alert];
                for (var i = 0; i < cells.Length; i++)
                {
                    Grid.SetColumn(cells[i], i);
                    cells[i].Margin = new(0, 0, 6, 0);
                    line.Children.Add(cells[i]);
                }
                _readings.Children.Add(line);
            }
            if (d.Values.Count == 0) _readings.Children.Add(Ui.Text(AppState.AwaitsApproval(d) ? "Readings start once the device is approved." : d.Type == ConfigValidator.UnmanagedType
                ? "This device is only shown, because it answered neither SNMP nor ping. If it does support one of them, set its type here." : "No readings yet.", 13, Palette.Muted));
            else if (_history is null) ShowHistory(d.Values.FirstOrDefault(v => _state.Metric(d, v.Metric)?.Kind == MetricKind.Gauge)?.Metric ?? d.Values[0].Metric);
        }
        foreach (var v in d.Values)
            if (_values.TryGetValue((v.Metric, v.Instance), out var text))
            {
                text.Text = DeviceRules.Format(_state.Metric(d, v.Metric), v.Value);
                text.Foreground = d.Connected == true ? Palette.Text : Palette.Unknown;
            }
    }

    private void ShowHistory(string metric)
    {
        _history = new(_state, new() { Metric = metric, Match = new() { Devices = [_id] }, RangeMinutes = Ranges[_range].Minutes }) { Height = 220 };
        var range = Ui.Choice(Ranges.Select(r => r.Name), r => r, Ranges[_range].Name);
        range.SelectionChanged += (_, _) =>
        {
            if (range.SelectedIndex < 0 || range.SelectedIndex == _range) return;
            _range = range.SelectedIndex;
            ShowHistory(metric);
        };
        _chart.Content = Ui.Column(Ui.Row(Ui.Text(_state.Metric(Device, metric)?.Name ?? metric, 13, bold: true), range), _history);
    }

    // Settings

    private Control SettingsForm(DeviceSettings settings)
    {
        var v = settings.Values;
        string[] types = [ConfigValidator.AutoType, ConfigValidator.UnmanagedType, .. _state.Config.DeviceTypes.Select(t => t.Id)];
        var name = new TextBox { Text = v.Name };
        var type = Ui.Choice(types, TypeName, v.Type);
        var site = Ui.Choice(["", .. _state.Config.Sites.Select(s => s.Id)], s => s.Length == 0 ? "None" : _state.SiteName(s), v.Site ?? "");
        var address = new TextBox { Text = v.Address };
        var port = new TextBox { Text = v.Port?.ToString(CultureInfo.CurrentCulture) };
        var credential = Ui.Choice(["", .. _state.Config.CredentialIds], c => c.Length == 0 ? "None" : c, v.Credential ?? "");
        var interval = new TextBox { Text = v.IntervalSeconds?.ToString(CultureInfo.CurrentCulture) };
        var url = new TextBox { Text = v.SettingsUrl };
        var tags = new TextBox { Text = string.Join(", ", v.Tags ?? []) };
        var enabled = new CheckBox { Content = "Monitor this device", IsChecked = v.Enabled };

        var form = Ui.Column(Ui.Field("Name", name), Ui.Field("Type", type, "Automatic uses the type recognised over SNMP."), Ui.Field("Site", site),
            Ui.Field("Address", address), Ui.Field("Port", port, "Empty uses the type's port."), Ui.Field("SNMP credential", credential),
            Ui.Field("Seconds between polls", interval, "Empty uses the type's or system's setting."),
            Ui.Field("Device web page", url, "Empty uses the type's address."), Ui.Field("Tags", tags, "Separated by commas."), enabled);
        if (!CanEdit)
        {
            foreach (var child in form.Children) child.IsEnabled = false;
            form.Children.Add(Ui.Text("Only engineers can change settings.", 12, Palette.Muted));
            return form;
        }

        var buttons = Ui.Row(Ui.Button("Save settings", async () =>
        {
            if (!TryNumber(port.Text, out var portValue) || portValue % 1 != 0) { Report("The port must be a whole number."); return; }
            if (!TryNumber(interval.Text, out var intervalValue)) { Report("The seconds between polls must be a number."); return; }
            await AppState.Try(async () =>
            {
                await _state.Client.SaveSettingsAsync(_id, new()
                {
                    Name = name.Text ?? "", Type = (string)type.SelectedItem!, Site = (string?)site.SelectedItem ?? "", Address = address.Text ?? "",
                    Port = (int?)portValue, Credential = (string?)credential.SelectedItem ?? "", IntervalSeconds = intervalValue, Enabled = enabled.IsChecked == true,
                    SettingsUrl = url.Text ?? "",
                    Tags = [.. (tags.Text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)],
                });
                Report("Settings saved.");
            }, Report);
        }, primary: true));
        if (!settings.FromFile)
        {
            var armed = false;
            Button remove = null!;
            remove = Ui.Button("Remove device", async () =>
            {
                if (!armed)
                {
                    armed = true;
                    remove.Content = "Click again to remove";
                    return;
                }
                await AppState.Try(async () =>
                {
                    await _state.Client.RemoveDeviceAsync(_id);
                    _back();
                }, Report);
            });
            buttons.Children.Add(remove);
        }
        form.Children.Add(buttons);
        return form;
    }

    private string TypeName(string id) => id switch
    {
        ConfigValidator.AutoType => "Automatic",
        ConfigValidator.UnmanagedType => "Show only, do not monitor",
        _ => _state.Config.DeviceTypes.FirstOrDefault(t => t.Id == id)?.Name ?? id,
    };

    internal static bool TryNumber(string? text, out double? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var number)) return false;
        value = number;
        return true;
    }

    // Alerts

    private void OpenAlert(AlertStart start) => _state.OpenAlert?.Invoke(start);

    private void RefreshRules(DeviceStatus d)
    {
        var rules = _state.Config.AlarmRules.Where(r => DeviceRules.Matches(r.Match, d)
            && r.AllConditions().Any(c => c.Metric == ConfigValidator.ReachableMetric || _state.TypeOf(d)?.Metrics.Any(m => m.Id == c.Metric) == true)).ToList();
        var stamp = _state.Config.Version + d.Type;
        if (stamp == _rulesShown) return;
        _rulesShown = stamp;
        _rules.Children.Clear();
        foreach (var rule in rules)
        {
            var text = Ui.Column(Ui.Text(rule.Name.Length > 0 ? rule.Name : rule.Id, 13, _state.SeverityBrush(rule.Severity), bold: true), Ui.Text(Describe(rule, d), 12, Palette.Muted));
            text.Spacing = 0;
            var line = new DockPanel();
            var buttons = Ui.Row();
            DockPanel.SetDock(buttons, Dock.Right);
            if (_state.Config.EditableRules.Contains(rule.Id))
            {
                if (CanEdit)
                    buttons.Children.AddRange([Ui.Button("Edit", () => OpenAlert(new(_id) { Rule = rule })), Ui.Button("Delete", async () =>
                        await AppState.Try(() => _state.Client.DeleteRuleAsync(rule.Id), Report))]);
            }
            else buttons.Children.Add(Ui.Text("From configuration file", 11, Palette.Muted));
            line.Children.AddRange([buttons, text]);
            _rules.Children.Add(line);
        }
        foreach (var rule in _state.Config.TrapRules.Where(r => _state.Config.EditableTrapRules.Contains(r.Id) && DeviceRules.Matches(r.Match, d)))
        {
            var text = Ui.Column(Ui.Text(rule.Name, 13, _state.SeverityBrush(rule.Severity ?? ""), bold: true), Ui.Text((rule.LogText is null ? $"When the trap {rule.Oid} arrives" : $"When a log message contains \"{rule.LogText}\"")
                + (rule.Times is { } times ? $" {times} times in {rule.WithinMinutes} min" : ""), 12, Palette.Muted));
            text.Spacing = 0;
            var line = new DockPanel();
            var buttons = Ui.Row(Ui.Button("Edit", () => OpenAlert(new(_id) { Trap = rule })),
                Ui.Button("Delete", async () => await AppState.Try(() => _state.Client.DeleteTrapRuleAsync(rule.Id), Report)));
            buttons.IsVisible = CanEdit;
            DockPanel.SetDock(buttons, Dock.Right);
            line.Children.AddRange([buttons, text]);
            _rules.Children.Add(line);
        }
        foreach (var rule in _state.Config.PatternRules.Where(r => r.Steps.Any(s => s.Device == _id)))
        {
            var steps = string.Join(rule.InOrder ? ", then " : " and ", rule.Steps.Select(s => $"{_state.Devices.GetValueOrDefault(s.Device)?.Name ?? s.Device}: "
                + (string.IsNullOrWhiteSpace(s.Label) ? PatternEvaluator.DescribeStep(s, _state.Config.DeviceTypes) : s.Label)));
            var text = Ui.Column(Ui.Text(rule.Name, 13, _state.SeverityBrush(rule.Severity), bold: true), Ui.Text($"{steps}, within {rule.WithinMinutes} min", 12, Palette.Muted));
            text.Spacing = 0;
            var line = new DockPanel();
            var buttons = Ui.Row(Ui.Button("Edit", () => OpenAlert(new(_id) { Pattern = rule })), Ui.Button("Delete", async () =>
                await AppState.Try(() => _state.Client.DeletePatternAsync(rule.Id), Report)));
            buttons.IsVisible = CanEdit && _state.Config.EditablePatternRules.Contains(rule.Id);
            DockPanel.SetDock(buttons, Dock.Right);
            line.Children.AddRange([buttons, text]);
            _rules.Children.Add(line);
        }
        if (rules.Count == 0) _rules.Children.Add(Ui.Text("No alerts yet.", 13, Palette.Muted));
        if (CanEdit) _rules.Children.Add(Ui.Button("New alert", () => OpenAlert(new(_id))));
    }

    private string Describe(AlarmRuleDef rule, DeviceStatus d)
    {
        var parts = rule.AllConditions().Select(c =>
        {
            var metric = _state.Metric(d, c.Metric);
            var name = c.Metric == ConfigValidator.ReachableMetric ? "Reachable" : metric?.Name ?? c.Metric;
            var value = c.Metric == ConfigValidator.ReachableMetric ? c.Value == 0 ? "no" : "yes" : DeviceRules.Format(metric, c.Value);
            return $"{name}{(c.Instance is null ? "" : " " + c.Instance)} {AlertPage.Words(c.When)} {value}" + (c.Counts() ? $" {c.Times} times in {c.WithinMinutes} min" : "");
        });
        return string.Join(rule.Combine == Combine.All ? " and " : " or ", parts) + (rule.ForSeconds > 0 ? $" for {rule.ForSeconds} s" : "")
            + (rule.Notify.Count > 0 ? ". Sends to " + string.Join(", ", rule.Notify.Select(n => _state.Config.Channels.FirstOrDefault(c => c.Id == n)?.Name ?? n)) : "");
    }

    // Discovery

    private void BuildDiscovery()
    {
        _discovery.Children.Clear();
        if (!CanEdit)
        {
            _discovery.Children.Add(Ui.Text("Only engineers can start a discovery.", 12, Palette.Muted));
            return;
        }
        _discovery.Children.AddRange([
            Ui.Text("Follows the links from this device to every device behind it. It only reads, and only contacts the allowed networks.", 12, Palette.Muted),
            Ui.Button("Discover", () =>
            {
                if (Device is { } d && System.Net.IPAddress.TryParse(d.Address, out _) && !MayContact(d.Address)) AskToAllow(d.Address);
                else _ = AppState.Try(StartDiscovery, Report);
            }, primary: true),
            _allow,
        ]);
        _allow.Content = null;
        ShowNetworks();
        var automatic = Ui.Column();
        _discovery.Children.Add(automatic);
        _ = AppState.Try(async () => ShowAutomatic(automatic, await _state.Client.GetDiscoveryAsync()), _ => { });
    }

    private bool MayContact(string address) => NetworkRanges.Contains(_state.Config.AllowedNetworks, address);

    private async Task StartDiscovery()
    {
        await _state.Client.StartDiscoveryAsync(_id);
        await FollowDiscovery();
    }

    /// <summary>Saves the networks for all servers, and then starts again.</summary>
    private async Task AllowAndDiscover(IReadOnlyCollection<string> networks)
    {
        foreach (var network in networks) await _state.Client.AllowNetworkAsync(network);
        _state.SetConfig(await _state.Client.GetConfigAsync());
        BuildDiscovery();
        await StartDiscovery();
    }

    private void AskToAllow(string address)
    {
        var form = Ui.Column(Ui.Text($"Discover may not contact {address} yet, because its network is not in the list of allowed networks.", 13));
        if (_state.Role < Role.Admin) form.Children.Add(Ui.Text("An administrator can allow it here.", 13));
        else
        {
            var network = new TextBox { Text = NetworkRanges.Suggest(address) };
            var problem = Ui.Text("", 13, Palette.Down);
            form.Children.AddRange([
                Ui.Field("Network to allow", network, $"/24 means every address that starts with {address[..address.LastIndexOf('.')]}. Discover contacts only devices that others report, and tries your SNMP login on them."),
                Ui.Text("This is an address on the internet. Allow it only if it belongs to you.", 13, Palette.Series[1]),
                Ui.Row(Ui.Button("Allow and discover", () =>
                {
                    problem.Text = NetworkRanges.Problem(network.Text) ?? (NetworkRanges.Contains([network.Text!], address) ? "" : $"{address} is not in this network.");
                    if (problem.Text.Length == 0) _ = AppState.Try(() => AllowAndDiscover([network.Text!]), text => problem.Text = text);
                }, primary: true), Ui.Button("Cancel", () => _allow.Content = null)), problem,
            ]);
            form.Children[2].IsVisible = !NetworkRanges.IsPrivate(address);
        }
        _allow.Content = new Border { Background = Palette.PanelLight, CornerRadius = new(5), Padding = new(12), Child = form };
        Dispatcher.UIThread.Post(() => form.BringIntoView(), DispatcherPriority.Background);
    }

    /// <summary>Offers the networks of devices that were found but not contacted.</summary>
    private void ShowOutside(IEnumerable<FoundDevice> devices)
    {
        var outside = devices.Where(d => d.Address is not null && !MayContact(d.Address)).GroupBy(d => NetworkRanges.Suggest(d.Address!)).OrderByDescending(g => g.Count()).ToList();
        if (outside.Count == 0) return;
        _discovery.Children.Add(Ui.Text("Some of these devices are in networks that Discover may not contact, so they are only shown.", 13, Palette.Series[1]));
        var choices = outside.Select(g => (Network: g.Key, Box: new CheckBox
        {
            Content = $"{g.Key} ({g.Count()} device{(g.Count() == 1 ? "" : "s")}{(NetworkRanges.IsPrivate(g.First().Address!) ? "" : ", on the internet")})",
            IsChecked = NetworkRanges.IsPrivate(g.First().Address!), IsEnabled = _state.Role >= Role.Admin,
        })).ToList();
        _discovery.Children.AddRange(choices.Select(c => c.Box));
        _discovery.Children.Add(_state.Role < Role.Admin ? Ui.Text("An administrator can allow them here.", 13) : Ui.Button("Allow selected networks and discover again", () =>
        {
            List<string> wanted = [.. choices.Where(c => c.Box.IsChecked == true).Select(c => c.Network)];
            if (wanted.Count > 0) _ = AppState.Try(() => AllowAndDiscover(wanted), Report);
        }));
    }

    private void ShowNetworks()
    {
        _discovery.Children.Add(Ui.Text("Allowed networks: " + string.Join(", ", _state.Config.AllowedNetworks), 12, Palette.Muted));
        if (_state.Role < Role.Admin) return;
        foreach (var network in _state.Config.RemovableNetworks)
            _discovery.Children.Add(Ui.Row(Ui.Text($"{network} was allowed in the app.", 12, Palette.Muted), Ui.Button("Remove", () => _ = AppState.Try(async () =>
            {
                await _state.Client.RemoveNetworkAsync(network);
                _state.SetConfig(await _state.Client.GetConfigAsync());
                BuildDiscovery();
            }, Report))));
    }

    private void ShowAutomatic(StackPanel panel, DiscoveryStatus status)
    {
        string When(DateTimeOffset time) => time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        panel.Children.Add(Ui.Text($"Scheduled discovery: {status.Schedule}" + (status.NextRun is { } next ? $", next {When(next)}" : "")
            + $". When a port comes up: {(status.OnPortUp ? "on" : "off")}.", 12, Palette.Muted));
        foreach (var run in status.History.Take(5))
        {
            var why = run.Reason switch { DiscoveryReason.PortUp => "port came up", DiscoveryReason.Schedule => "scheduled", _ => "started by hand" };
            panel.Children.Add(Ui.Text($"{When(run.StartedAt)}, {_state.Devices.GetValueOrDefault(run.Root)?.Name ?? run.Root}, {why}: "
                + (run.Message.Length > 0 ? run.Message : $"{run.Found} seen, {run.Added} new"), 11, Palette.Muted));
        }
    }

    private async Task FollowDiscovery()
    {
        var progress = Ui.Text("", 13);
        _discovery.Children.Add(progress);
        DiscoveryStatus status;
        do
        {
            await Task.Delay(500);
            status = await _state.Client.GetDiscoveryAsync();
            progress.Text = status.Running ? $"{status.Message}. {status.Found} found so far." : status.Message;
        } while (status.Running);

        BuildDiscovery();
        _discovery.Children.Add(Ui.Text(status.Message, 13, bold: true));
        foreach (var warning in status.Warnings) _discovery.Children.Add(Ui.Text(warning, 12, Palette.Series[1]));
        var choices = new List<(CheckBox Box, string Key)>();
        foreach (var found in status.Devices)
        {
            var label = new Grid { ColumnDefinitions = new("26,Auto,*"), ColumnSpacing = 6 };
            Control[] parts = [new PathIcon { Data = _state.Icon(found.Icon), Foreground = found.AnswersSnmp ? Palette.Ok : Palette.Unknown, Width = 18, Height = 18 },
                Ui.Text(found.Name, 13), Ui.Text(string.Join(". ", new[] { found.Address == found.Name ? null : found.Address, found.ExistingId is null || found.Address is null || !MayContact(found.Address) ? found.Note : null }.OfType<string>()), 12, Palette.Muted)];
            for (var i = 0; i < parts.Length; i++)
            {
                Grid.SetColumn(parts[i], i);
                label.Children.Add(parts[i]);
            }
            if (!status.NeedsApproval || found.ExistingId is not null)
            {
                _discovery.Children.Add(label);
                continue;
            }
            var box = new CheckBox { Content = label, IsChecked = true };
            choices.Add((box, found.Key));
            _discovery.Children.Add(box);
        }
        ShowOutside(status.Devices);
        if (choices.Count > 0)
            _discovery.Children.Add(Ui.Button("Add selected devices", async () => await AppState.Try(async () =>
            {
                await _state.Client.AddDiscoveredAsync([.. choices.Where(c => c.Box.IsChecked == true).Select(c => c.Key)]);
                BuildDiscovery();
                Report("The devices were added.");
            }, Report), primary: true));
    }
}
