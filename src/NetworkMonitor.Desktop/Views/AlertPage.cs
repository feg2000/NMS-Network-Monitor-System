using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Desktop.Views;

/// <summary>What the alert form begins with: an event, a reading or an existing alert.</summary>
public sealed record AlertStart(string Device)
{
    public EventItem? Event { get; init; }
    public MetricValue? Reading { get; init; }
    public AlarmRuleDef? Rule { get; init; }
    public TrapRuleDef? Trap { get; init; }
    public PatternRuleDef? Pattern { get; init; }
}

/// <summary>
/// Creates or changes an alert with one or more conditions, on one device or several. The conditions decide
/// which kind of rule is saved: for readings of one device, for a trap, or for things that happen close together.
/// </summary>
public sealed class AlertPage : UserControl, ILive
{
    private sealed record Choice(string? Metric, string? Instance, string? Oid, string Label)
    {
        public static readonly Choice Log = new(null, null, null, "Log message that contains");
        public bool IsLog => this == Log;

        /// <summary>A trap or log message happens at one moment. A reading stays true for some time.</summary>
        public bool Happens => Metric is null;
        public bool Same(Choice other) => (Metric, Instance, Oid) == (other.Metric, other.Instance, other.Oid);
        public override string ToString() => Label;
    }

    private sealed record Option(double Value, string Name)
    {
        public override string ToString() => Name;
    }

    private sealed record Condition(string Device, Choice? What = null, Comparison When = Comparison.Equal, double? Value = null, double? Clear = null, int? Times = null, double? Within = null, string? Text = null);

    private sealed class Line
    {
        public required AutoCompleteBox Device { get; init; }
        public ComboBox What { get; } = new() { PlaceholderText = "Choose what to watch" };
        public required ComboBox When { get; init; }
        public ComboBox State { get; } = new() { PlaceholderText = "Choose" };
        public required TextBox Value { get; init; }
        public required TextBox Clear { get; init; }
        public required TextBox Times { get; init; }
        public required TextBox Within { get; init; }
        public Control ClearPart = null!, CountPart = null!, Root = null!;
        public Button Up = null!, Remove = null!;

        /// <summary>Kept here because the list reports a selection late, so its events do not tell who made it.</summary>
        public Choice? Chosen;
        public bool HasStates;
    }

    private const int AllTrue = 0, CloseTogether = 2;
    private static readonly Comparison[] Comparisons = [Comparison.Above, Comparison.Below, Comparison.Equal, Comparison.NotEqual];
    private readonly AppState _state;
    private readonly AlertStart _start;
    private readonly Action<string?> _close;
    private readonly Action<List<string>> _watch;
    private readonly string _newId = $"user-{Guid.NewGuid().ToString("N")[..12]}";
    private readonly Dictionary<string, string> _devices;
    private readonly Dictionary<string, List<Choice>> _traps = [];
    private readonly List<Line> _lines = [];
    private readonly StackPanel _conditions = new() { Spacing = 8 }, _outcome = Ui.Column();
    private readonly TextBox _name = new() { PlaceholderText = "For example: Power problem" }, _seconds, _minutes;
    private readonly ComboBox _raise, _scope = new(), _severity;
    private readonly CheckBox _inOrder, _ongoing;
    private readonly List<(CheckBox Box, string Id)> _channels;
    private readonly TextBlock _message = Ui.Text("", 13, Palette.Accent), _applies = Ui.Text("", 14), _note = Ui.Text("", 12, Palette.Muted);
    private readonly Control _raiseField, _scopeField, _appliesField, _secondsField, _minutesField;
    private readonly Button _test;
    private List<string> _watched = [];

    public static string Words(Comparison c) => c switch
    {
        Comparison.Above => "is above", Comparison.Below => "is below", Comparison.Equal => "is", _ => "is not",
    };

    public AlertPage(AppState state, AlertStart start, Action<List<string>> watch, Action<string?> close)
    {
        (_state, _start, _watch, _close) = (state, start, watch, close);
        _devices = state.Devices.Values.GroupBy(Label).ToDictionary(g => g.Key, g => g.First().Id);
        var isNew = start is { Rule: null, Trap: null, Pattern: null };
        var oldSeverity = start.Rule?.Severity ?? start.Trap?.Severity ?? start.Pattern?.Severity;
        var oldNotify = start.Rule?.Notify ?? start.Trap?.Notify ?? start.Pattern?.Notify ?? [];
        var ranked = state.Config.Severities.OrderByDescending(s => s.Rank).ToList();

        _name.Text = start.Rule?.Name ?? start.Trap?.Name ?? start.Pattern?.Name;
        _severity = Ui.Choice(ranked, s => s.Name, ranked.FirstOrDefault(s => s.Id == oldSeverity) ?? ranked.Skip(1).FirstOrDefault() ?? ranked.FirstOrDefault());
        _seconds = new() { Text = Number(start.Rule?.ForSeconds ?? 0) };
        _minutes = new() { Text = Number(start.Pattern?.WithinMinutes ?? 5) };
        _inOrder = new() { Content = "Only in this order", IsChecked = start.Pattern?.InOrder ?? false };
        _ongoing = new() { Content = "Something that began earlier also counts, as long as it is still true", IsChecked = start.Pattern?.CountOngoing ?? true };
        _channels = [.. state.Config.Channels.Select(c => (new CheckBox { Content = c.Name, IsChecked = isNew ? c.Type == ChannelType.Desktop : oldNotify.Contains(c.Id) }, c.Id))];
        var notify = new WrapPanel();
        notify.Children.AddRange(_channels.Select(c => c.Box));

        _raise = new() { ItemsSource = new[] { "All conditions are true at the same time", "Any condition is true", "All conditions happen within some minutes" } };
        _raise.SelectedIndex = start.Pattern is not null ? CloseTogether : start.Rule?.Combine == Combine.Any ? 1 : AllTrue;
        _raise.SelectionChanged += (_, _) => Arrange();
        _raiseField = Ui.Field("Raise when", _raise);
        _scopeField = Ui.Field("Applies to", _scope);
        _appliesField = Ui.Column(Ui.Text("Applies to", 12, Palette.Muted), _applies);
        _secondsField = Ui.Field("For at least this many seconds", _seconds);
        _minutesField = Ui.Field("Within this many minutes", _minutes);
        _test = Ui.Button("Test on past data", () => _ = Test());

        foreach (var condition in Conditions()) AddLine(condition);
        ShowScope(start.Rule is { Match.Types.Count: > 0 } || start.Trap is { Match.Types.Count: > 0 });
        if (start.Event is { Kind: EventKind.Trap }) _name.Text = _lines[0].Chosen is { } trap ? TrapName(trap) : "";
        if (start.Event is { Kind: EventKind.Log } line) _name.Text = Cut(line.Text);

        var form = Ui.Column(Ui.Text(isNew ? "New alert" : "Change alert", 20, bold: true), Ui.Field("Name", _name),
            Ui.Text("Conditions. Each can be on a different device.", 12, Palette.Muted), _conditions,
            Ui.Button("Add condition", () => AddLine(new(DeviceOf(_lines[^1]) ?? _start.Device))),
            _raiseField, _minutesField, _inOrder, _ongoing, _note, _scopeField, _appliesField, _secondsField, Ui.Field("Severity", _severity),
            Ui.Text("Send to", 12, Palette.Muted), notify, Ui.Row(Ui.Button("Save alert", () => _ = Save(), primary: true), _test, Ui.Button("Cancel", () => close(null))), _message, _outcome);
        form.Margin = new(12);
        var page = new Grid { ColumnDefinitions = { new(GridLength.Star) { MaxWidth = 1000 } } };   // the same width for any conditions
        page.Children.Add(form);
        Content = new ScrollViewer { Content = page };
    }

    private static string Number(double? value) => value?.ToString("0.###", CultureInfo.CurrentCulture) ?? "";
    private static string Label(DeviceStatus d) => d.Address.Length > 0 ? $"{d.Name} ({d.Address})" : d.Name;
    private static string Cut(string text) => text.Length > 80 ? text[..80] : text;
    private string NameOf(string device) => _state.Devices.GetValueOrDefault(device)?.Name ?? device;
    private string Names(IEnumerable<string> devices)
    {
        var names = devices.Select(NameOf).ToList();
        return names.Count < 2 ? string.Concat(names) : $"{string.Join(", ", names.SkipLast(1))} and {names[^1]}";
    }

    private string? DeviceOf(Line line) => line.Device.SelectedItem is string label ? _devices.GetValueOrDefault(label) : null;
    private static string TrapName(Choice trap) => trap.Label.StartsWith("Trap: ") ? trap.Label[6..] : trap.Label;
    private static Choice Trap(string oid, string text) => new(null, null, oid, text.StartsWith("Trap ") ? Cut(text) : $"Trap: {Cut(text)}");

    private Choice Reading(string device, string metric, string? instance)
    {
        if (metric == ConfigValidator.ReachableMetric) return new(metric, null, null, "Connection");
        var m = Metric(device, metric);
        return new(metric, instance, null, $"{m?.Name ?? metric}{(instance is null ? m?.Table == true ? ", any" : "" : " " + instance)}{(m is { Kind: not MetricKind.State, Unit.Length: > 0 } ? $" ({m.Unit})" : "")}");
    }

    private MetricDef? Metric(string device, string metric) => _state.Metric(_state.Devices.GetValueOrDefault(device), metric);

    private IEnumerable<Condition> Conditions()
    {
        var device = _start.Device;
        if (_start.Rule is { } rule)
            return rule.AllConditions().Select(c => new Condition(device, Reading(device, c.Metric, c.Instance), c.When, c.Value, c.ClearValue, c.Times, c.WithinMinutes));
        if (_start.Trap is { } trap) return [new(device, trap.LogText is null ? Trap(trap.Oid, trap.Name) : Choice.Log, Times: trap.Times, Within: trap.WithinMinutes, Text: trap.LogText)];
        if (_start.Pattern is { } pattern)
            return pattern.Steps.Select(s => new Condition(s.Device, s.LogText is not null ? Choice.Log : s.Oid is not null ? Trap(s.Oid, s.Label ?? $"Trap {s.Oid}") : Reading(s.Device, s.Metric!, s.Instance), s.When, s.Value, Text: s.LogText));
        if (_start.Event is { Kind: EventKind.Trap } received) return [new(device, Trap(received.Source, received.Text))];
        if (_start.Event is { Kind: EventKind.Log } line) return [new(device, Choice.Log, Text: line.Text)];
        if (_start.Event is { } e) return [new(device, Reading(device, e.Source, e.Instance.Length > 0 ? e.Instance : null), Comparison.Equal, e.Value)];
        if (_start.Reading is { } r)
            return [new(device, Reading(device, r.Metric, r.Instance.Length > 0 ? r.Instance : null), Metric(device, r.Metric)?.Kind == MetricKind.State ? Comparison.Equal : Comparison.Above, r.Value)];
        return [new(device)];
    }

    // Conditions

    private void AddLine(Condition c)
    {
        var line = new Line
        {
            Device = new()
            {
                ItemsSource = _devices.Keys.Order(StringComparer.CurrentCulture).ToList(), FilterMode = AutoCompleteFilterMode.Contains, MinimumPrefixLength = 0,
                PlaceholderText = "Type part of a name", SelectedItem = _devices.FirstOrDefault(d => d.Value == c.Device).Key,
            },
            When = Ui.Choice(Comparisons.Select(Words), w => w, Words(c.When)),
            Value = new() { Text = c.Text ?? Number(c.Value), PlaceholderText = "Value" },
            Clear = new() { Text = Number(c.Clear), Width = 80 },
            Times = new() { Text = c.Times?.ToString(CultureInfo.CurrentCulture), Width = 60 },
            Within = new() { Text = Number(c.Within), Width = 60 },
        };
        foreach (var (control, label) in new (Control, string)[] { (line.Device, "Device"), (line.What, "Condition"), (line.When, "Comparison"), (line.State, "State"),
            (line.Value, "Value"), (line.Clear, "Clears at"), (line.Times, "Times"), (line.Within, "Within minutes") })
        {
            control.HorizontalAlignment = HorizontalAlignment.Stretch;
            AutomationProperties.SetName(control, label);
        }
        line.Up = Ui.Button("Up", () =>
        {
            var at = _lines.IndexOf(line);
            if (at <= 0) return;
            _lines.RemoveAt(at);
            _lines.Insert(at - 1, line);
            _conditions.Children.Move(at, at - 1);
            Arrange();
        });
        line.Remove = Ui.Button("Remove", () =>
        {
            _lines.Remove(line);
            _conditions.Children.Remove(line.Root);
            Arrange();
        });

        var grid = new Grid { ColumnDefinitions = new("230,*,110,170,Auto"), RowDefinitions = new("Auto,Auto"), ColumnSpacing = 6, RowSpacing = 6 };
        var buttons = Ui.Row(line.Up, line.Remove);
        foreach (var (control, column) in new (Control, int)[] { (line.Device, 0), (line.What, 1), (line.When, 2), (line.State, 3), (line.Value, 3), (buttons, 4) })
        {
            Grid.SetColumn(control, column);
            grid.Children.Add(control);
        }
        line.CountPart = Ui.Row(Ui.Text("Optional: only if it happens", 12, Palette.Muted), line.Times, Ui.Text("times within", 12, Palette.Muted), line.Within, Ui.Text("minutes", 12, Palette.Muted));
        line.ClearPart = Ui.Row(Ui.Text("Optional: clears at", 12, Palette.Muted), line.Clear);
        line.ClearPart.Margin = new(0, 0, 16, 0);
        var options = new WrapPanel();
        options.Children.AddRange([line.ClearPart, line.CountPart]);
        Grid.SetRow(options, 1);
        Grid.SetColumnSpan(options, 5);
        grid.Children.Add(options);
        line.Root = new Border { Background = Palette.PanelLight, CornerRadius = new(5), Padding = new(10, 8), Child = grid };

        _lines.Add(line);
        _conditions.Children.Add(line.Root);
        Fill(line, c.What);
        ShowStates(line, c.Value);
        line.Device.SelectionChanged += (_, _) =>
        {
            if (DeviceOf(line) is null) return;
            Fill(line, null);
            ShowStates(line, null);
            Arrange();
        };
        line.What.SelectionChanged += (_, _) =>
        {
            if (line.What.SelectedItem is not Choice chosen || line.Chosen?.Same(chosen) == true) return;
            line.Chosen = chosen;
            line.Value.Text = line.Clear.Text = "";
            var states = ShowStates(line, null);
            line.When.SelectedIndex = Array.IndexOf(Comparisons, states ? Comparison.Equal : Comparison.Above);
            Arrange();
        };
        Arrange();
    }

    /// <summary>Lists what can be watched on the device of this line. Rows and traps arrive a little later.</summary>
    private void Fill(Line line, Choice? keep)
    {
        line.Chosen = keep;
        if (DeviceOf(line) is not { } id) return;
        LoadTraps(id);
        List<Choice> choices = [Reading(id, ConfigValidator.ReachableMetric, null)];
        if (_state.Devices.GetValueOrDefault(id) is { } device)
            foreach (var metric in _state.TypeOf(device)?.Metrics ?? [])
            {
                choices.Add(Reading(id, metric.Id, null));
                choices.AddRange(device.Values.Where(v => v.Metric == metric.Id && v.Instance.Length > 0).Select(v => Reading(id, metric.Id, v.Instance)));
            }
        choices.AddRange([.. _traps[id], Choice.Log]);
        if (keep is not null && !choices.Any(c => c.Same(keep))) choices.Add(keep);
        if (line.What.ItemsSource is List<Choice> shown && shown.SequenceEqual(choices)) return;

        line.What.ItemsSource = choices;
        line.What.SelectedItem = keep is null ? null : choices.First(c => c.Same(keep));
    }

    private async void LoadTraps(string device)
    {
        if (_traps.ContainsKey(device)) return;
        var known = _state.Config.TrapRules.Where(r => r.LogText is null && r.Name.Length > 0 && _state.Devices.GetValueOrDefault(device) is { } d && DeviceRules.Matches(r.Match, d))
            .Select(r => Trap(r.Oid, r.Name)).DistinctBy(t => t.Oid).ToList();
        _traps[device] = known;
        await AppState.Try(async () =>
        {
            var now = DateTimeOffset.UtcNow;
            var received = await _state.Client.GetEventsAsync(new() { Device = device, Kinds = [EventKind.Trap], From = now.AddDays(-90), To = now.AddMinutes(1), Limit = 1000 });
            _traps[device] = [.. known.Concat(received.Items.Where(e => e.Kind == EventKind.Trap && e.Device == device && e.Source.Length > 0).Select(e => Trap(e.Source, e.Text))).DistinctBy(t => t.Oid)];
            Refresh();
        }, _ => { });
    }

    /// <summary>A state is chosen by name instead of typing its number.</summary>
    private bool ShowStates(Line line, double? value)
    {
        List<Option> options = line.Chosen?.Metric switch
        {
            null => [],
            ConfigValidator.ReachableMetric => [new(0, "Not responding"), new(1, "Responding")],
            { } metric => [.. (DeviceOf(line) is { } id && Metric(id, metric) is { Kind: MetricKind.State } m ? m.States : []).Select(s => new Option(s.Key, s.Value.Name))],
        };
        if (options.Count > 0 && value is { } v && options.All(o => o.Value != v)) options.Add(new(v, Number(v)));
        line.State.ItemsSource = options;
        line.State.SelectedItem = options.FirstOrDefault(o => o.Value == value);
        return line.HasStates = options.Count > 0;
    }

    public void Refresh()
    {
        foreach (var line in _lines)
            if (!line.What.IsDropDownOpen) Fill(line, line.Chosen);
    }

    // The rest of the form follows from the conditions

    private bool Combined => _lines.Count > 1 && _raise.SelectedIndex == CloseTogether;
    private bool OnlyEvent => _lines is [{ Chosen.Happens: true }];

    private void Arrange()
    {
        if (_lines.Count == 0) return;
        var devices = _lines.Select(DeviceOf).OfType<string>().Distinct().ToList();
        var mustCombine = _lines.Count > 1 && (devices.Count > 1 || _lines.Any(l => l.Chosen?.Happens == true));
        if (mustCombine && _raise.SelectedIndex != CloseTogether)
        {
            _raise.SelectedIndex = CloseTogether;   // arranges again
            return;
        }
        _raise.IsEnabled = !mustCombine;
        _raiseField.IsVisible = _lines.Count > 1;
        _minutesField.IsVisible = _inOrder.IsVisible = _ongoing.IsVisible = _appliesField.IsVisible = Combined;
        _scopeField.IsVisible = !Combined;
        _secondsField.IsVisible = !Combined && !OnlyEvent;
        _test.IsVisible = !OnlyEvent;
        _applies.Text = "Only " + Names(devices);
        ShowScope(_scope.SelectedIndex == 1);

        var unused = false;
        for (var i = 0; i < _lines.Count; i++)
        {
            var line = _lines[i];
            var (happens, log, states) = (line.Chosen?.Happens == true, line.Chosen?.IsLog == true, line.HasStates);
            line.When.IsVisible = !happens;
            line.State.IsVisible = !happens && states;
            line.Value.IsVisible = log || !happens && !states;
            line.Value.PlaceholderText = log ? "Text" : "Value";
            Grid.SetColumn(line.Value, log ? 2 : 3);
            Grid.SetColumnSpan(line.Value, log ? 2 : 1);
            line.ClearPart.IsVisible = !Combined && !happens && !states;
            line.CountPart.IsVisible = !Combined;
            line.Up.IsVisible = Combined && i > 0;
            line.Remove.IsVisible = _lines.Count > 1;
            unused |= !string.IsNullOrWhiteSpace(line.Clear.Text) || !string.IsNullOrWhiteSpace(line.Times.Text);
        }
        _note.Text = OnlyEvent ? "This has no end, so the alarm stays until someone acknowledges it."
                + (_lines[0].Chosen!.IsLog ? " Shorten the text if other times, names or numbers should count as well." : "")
            : Combined && unused ? "Counting and clear values are not used when conditions have to happen within some minutes." : "";
        _note.IsVisible = _note.Text.Length > 0;

        if (devices.SequenceEqual(_watched)) return;
        _watched = devices;
        _watch(devices);
    }

    private void ShowScope(bool everyOfType)
    {
        var device = _state.Devices.GetValueOrDefault(DeviceOf(_lines[0]) ?? _start.Device);
        string[] scopes = [$"Only {device?.Name ?? _start.Device}", $"Every {(device is null ? null : _state.TypeOf(device)?.Name) ?? "device of this type"}"];
        if (_scope.ItemsSource is not string[] shown || !shown.SequenceEqual(scopes)) _scope.ItemsSource = scopes;
        _scope.SelectedIndex = everyOfType ? 1 : 0;
    }

    // Saving and testing

    /// <summary>An AlarmRuleDef, TrapRuleDef or PatternRuleDef, or null after telling what is missing.</summary>
    private object? Read(bool needsName)
    {
        object? Problem(string text)
        {
            _message.Text = text;
            return null;
        }

        _message.Text = "";
        if (needsName && string.IsNullOrWhiteSpace(_name.Text)) return Problem("Give the alert a name.");
        if (_severity.SelectedItem is not SeverityDef severity) return Problem("Choose a severity.");
        var read = new List<Condition>();
        foreach (var line in _lines)
        {
            if (DeviceOf(line) is not { } id) return Problem("Choose a device from the list for every condition.");
            if (line.Chosen is not { } what) return Problem("Choose what to watch in every condition.");
            double? value = 0, clear = null, times = null, within = null;
            var text = what.IsLog ? line.Value.Text?.Trim() ?? "" : null;
            if (text?.Length < 3) return Problem("Enter at least 3 characters of the log message.");
            if (what.Metric is not null)
            {
                if (line.HasStates) value = (line.State.SelectedItem as Option)?.Value;
                else if (!DevicePage.TryNumber(line.Value.Text, out value)) value = null;
                if (value is null) return Problem(line.HasStates ? "Choose a state in every condition." : "Every condition needs a number.");
            }
            if (!Combined)
            {
                if (what.Metric is not null && !line.HasStates && !DevicePage.TryNumber(line.Clear.Text, out clear)) return Problem("The value at which it clears must be a number.");
                if (!DevicePage.TryNumber(line.Times.Text, out times) || !DevicePage.TryNumber(line.Within.Text, out within)
                    || times is null != within is null || times is not null && (times < 2 || times % 1 != 0 || within <= 0))
                    return Problem("To count, enter both how many times (at least 2) and within how many minutes.");
            }
            read.Add(new(id, what, Comparisons[line.When.SelectedIndex], value, clear, (int?)times, within, text));
        }

        var name = _name.Text?.Trim() ?? "";
        List<string> notify = [.. _channels.Where(c => c.Box.IsChecked == true).Select(c => c.Id)];
        if (Combined)
        {
            if (!DevicePage.TryNumber(_minutes.Text, out var minutes) || minutes is not > 0) return Problem("The number of minutes is not valid.");
            return new PatternRuleDef
            {
                Id = _start.Pattern?.Id ?? _newId, Name = name, Severity = severity.Id, Notify = notify, WithinMinutes = minutes.Value,
                InOrder = _inOrder.IsChecked == true, CountOngoing = _ongoing.IsChecked == true,
                Steps = [.. read.Select(c => c.Text is not null ? new PatternStepDef { Device = c.Device, LogText = c.Text } : c.What!.Oid is not null
                    ? new PatternStepDef { Device = c.Device, Oid = c.What.Oid, Label = TrapName(c.What) }
                    : new PatternStepDef { Device = c.Device, Metric = c.What.Metric, Instance = c.What.Instance, When = c.When, Value = c.Value!.Value })],
            };
        }

        var first = read[0];
        var match = _scope.SelectedIndex == 1 && _state.Devices.GetValueOrDefault(first.Device)?.Type is { } type ? new MatchDef { Types = [type] } : new MatchDef { Devices = [first.Device] };
        if (OnlyEvent)
            return new TrapRuleDef
            {
                Id = _start.Trap?.Id ?? _newId, Name = name, Severity = severity.Id, Notify = notify, Match = match, Oid = first.What!.Oid ?? "", LogText = first.Text,
                Times = first.Times, WithinMinutes = first.Within, Message = first.Text is null ? "{device}: {rule}" : "{device}: {text}",
            };

        if (!DevicePage.TryNumber(_seconds.Text, out var seconds) || seconds < 0) return Problem("The number of seconds is not valid.");
        return new AlarmRuleDef
        {
            Id = _start.Rule?.Id ?? _newId, Name = name, Severity = severity.Id, Notify = notify, Match = match, ForSeconds = seconds ?? 0,
            Combine = _raise.SelectedIndex == 1 ? Combine.Any : Combine.All, Message = "{device}: {rule} ({values})",
            Conditions = [.. read.Select(c => new AlarmConditionDef
            {
                Metric = c.What!.Metric!, Instance = c.What.Instance, When = c.When, Value = c.Value!.Value, ClearValue = c.Clear, Times = c.Times, WithinMinutes = c.Within,
            })],
        };
    }

    private async Task Save()
    {
        if (Read(needsName: true) is not { } wanted) return;
        await AppState.Try(async () =>
        {
            await (wanted switch
            {
                AlarmRuleDef r => _state.Client.SaveRuleAsync(r), TrapRuleDef t => _state.Client.SaveTrapRuleAsync(t), _ => _state.Client.SavePatternAsync((PatternRuleDef)wanted),
            });

            // Changed conditions can need another kind of rule, which then replaces the old one.
            if (_start.Rule is { } rule && wanted is not AlarmRuleDef) await _state.Client.DeleteRuleAsync(rule.Id);
            if (_start.Trap is { } trap && wanted is not TrapRuleDef) await _state.Client.DeleteTrapRuleAsync(trap.Id);
            if (_start.Pattern is { } pattern && wanted is not PatternRuleDef) await _state.Client.DeletePatternAsync(pattern.Id);
            _close($"The alert \"{_name.Text!.Trim()}\" is saved. It is listed on the page of {Names(_lines.Select(DeviceOf).OfType<string>().Distinct())}.");
        }, text => _message.Text = text);
    }

    private async Task Test()
    {
        if (Read(needsName: false) is not { } wanted) return;
        _outcome.Children.Clear();
        _outcome.Children.Add(Ui.Text("Testing...", 13, Palette.Muted));
        await AppState.Try(async () => ShowTest(wanted is PatternRuleDef p ? await _state.Client.TestPatternAsync(p, 14) : await _state.Client.TestRuleAsync((AlarmRuleDef)wanted, 14), wanted is PatternRuleDef), text =>
        {
            _outcome.Children.Clear();
            _message.Text = text;
        });
    }

    private void ShowTest(AlertTestResult result, bool combined)
    {
        static string When(DateTimeOffset time) => time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        _outcome.Children.Clear();
        _outcome.Children.Add(Ui.Text($"Since {When(result.Since)} it would have been raised {result.Count} time{(result.Count == 1 ? "" : "s")}"
            + (!combined && result.Devices > 1 ? $" on {result.Devices} devices." : ".") + (result.Partial ? " Not all data was tested, because there is too much." : ""), 13,
            result.Count == 0 ? Palette.Text : Palette.Series[1], bold: true));
        foreach (var f in result.Firings.Take(15))
        {
            var length = f.To is { } end ? $"for {(end - f.From).TotalMinutes:0.#} min" : "still true";
            _outcome.Children.Add(Ui.Text(combined ? When(f.From) : $"{When(f.From)}, {length}" + (result.Devices > 1 ? $", {NameOf(f.Device)}" : "") + $"  {f.Message}", 12, Palette.Muted));
        }
        if (result.Count > 15) _outcome.Children.Add(Ui.Text($"and {result.Count - 15} more", 12, Palette.Muted));
        if (_lines.Any(l => l.Chosen?.Happens == true)) _outcome.Children.Add(Ui.Text("Traps and log messages can be tested only as far back as they have been recorded.", 11, Palette.Muted));
    }
}
