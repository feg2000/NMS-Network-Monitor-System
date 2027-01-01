using System.Globalization;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Threading;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;
using NetworkMonitor.Desktop.Controls;

namespace NetworkMonitor.Desktop.Views;

/// <summary>Creates or changes one pane of a dashboard. The pane is shown beside the form as it will look.</summary>
public sealed class PaneForm : UserControl, ILive
{
    private sealed record Kind(string Name, WidgetType Type, double Width, int Height);
    private sealed record Reading(string Id, string Name, string Label, bool Table)
    {
        public override string ToString() => Label;
    }
    private sealed record Number(string Name, double Value);
    private sealed record Option(string Name, string Value);

    private static readonly Kind[] Kinds =
    [
        new("Line chart", WidgetType.Chart, 0.5, 2), new("Bars", WidgetType.Gauge, 0.5, 1), new("Table of readings", WidgetType.Table, 0.5, 2), new("One large number", WidgetType.Stat, 0.25, 1),
        new("Device tiles", WidgetType.DeviceOverview, 1, 2), new("Network diagram", WidgetType.Topology, 1, 3), new("Alarms", WidgetType.AlarmList, 0.5, 2), new("Log messages", WidgetType.Logs, 1, 2),
    ];
    private static readonly Number[] Periods =
    [
        new("Last 15 minutes", 15), new("Last hour", 60), new("Last 6 hours", 360), new("Last 24 hours", 1440), new("Last 7 days", 10080), new("Last 30 days", 43200), new("Last year", 525600),
    ];
    private static readonly Number[] Heights = [new("Low", 1), new("Medium", 2), new("High", 3), new("Very high", 4)];
    private static readonly Option[] Levels = [new("All messages", ""), new("Warnings and worse", "warning"), new("Errors and worse", "error"), new("Critical and worse", "critical")];
    private const string All = "all", Some = "devices", OneType = "type", OneSite = "site", Kept = "kept";

    private readonly AppState _state;
    private readonly WidgetDef? _old;
    private readonly int _columns;
    private readonly Action<WidgetDef> _watch;
    private readonly ComboBox _kind, _reading = new() { PlaceholderText = "Choose" }, _scope, _type, _site, _period, _level, _width, _height;
    private readonly AutoCompleteBox _add;
    private readonly WrapPanel _devices = new(), _rows = new();
    private readonly TextBox _title = new() { MaxLength = 100 }, _text = new() { PlaceholderText = "Any text" }, _min = new(), _max = new();
    private readonly Control _readingField, _addField, _typeField, _siteField, _rowsField, _periodField, _textField, _levelField, _limits;
    private readonly TextBlock _problem = Ui.Text("", 13, Palette.Down);
    private readonly ContentControl _preview = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly Dictionary<string, string> _known;
    private readonly List<string> _chosen = [];
    private readonly HashSet<string> _chosenRows = [];
    private List<string> _shownRows = [];
    private string _watched = "", _previewed = "";
    private bool _filling = true;
    private ILive? _live;

    /// <param name="watch">Called when the preview needs other readings.</param>
    /// <param name="done">Called with the pane, or with null for "Cancel". Returns a problem, or null.</param>
    public PaneForm(AppState state, WidgetDef? old, int columns, Action<WidgetDef> watch, Func<WidgetDef?, Task<string?>> done)
    {
        (_state, _old, _columns, _watch) = (state, old, columns, watch);
        _known = state.Devices.Values.GroupBy(d => d.Address.Length > 0 ? $"{d.Name} ({d.Address})" : d.Name).ToDictionary(g => g.Key, g => g.First().Id);

        _kind = Ui.Choice(Kinds, k => k.Name, Kinds.FirstOrDefault(k => k.Type == old?.Type) ?? Kinds[0]);
        List<Option> scopes = [new("All devices", All), new("Chosen devices", Some), new("One kind of device", OneType)];
        if (state.Config.Sites.Count > 0) scopes.Add(new("One site", OneSite));
        var scope = old is null ? All : ScopeOf(old.Match);
        if (scope == Kept) scopes.Add(new("As it was", Kept));
        _scope = Ui.Choice(scopes, s => s.Name, scopes.First(s => s.Value == scope));
        List<Option> types = [.. UsedTypes().Select(t => new Option(t.Name.Length > 0 ? t.Name : t.Id, t.Id))], sites = [.. state.Config.Sites.Select(s => new Option(s.Name.Length > 0 ? s.Name : s.Id, s.Id))];
        if (scope == OneType && types.All(t => t.Value != old!.Match.Types[0])) types.Add(new(old!.Match.Types[0], old.Match.Types[0]));
        if (scope == OneSite && sites.All(s => s.Value != old!.Match.Sites[0])) sites.Add(new(old!.Match.Sites[0], old.Match.Sites[0]));
        _type = Ui.Choice(types, t => t.Name, types.FirstOrDefault(t => scope == OneType && t.Value == old!.Match.Types[0]) ?? types.FirstOrDefault());
        _site = Ui.Choice(sites, s => s.Name, sites.FirstOrDefault(s => scope == OneSite && s.Value == old!.Match.Sites[0]) ?? sites.FirstOrDefault());
        _period = Numbers(Periods, old?.RangeMinutes ?? 60, v => $"Last {Ui.Duration(TimeSpan.FromMinutes(v))}");
        var levels = old?.LogLevel is { } other && Levels.All(l => l.Value != other) ? [.. Levels, new($"Level {other} and worse", other)] : Levels;
        _level = Ui.Choice(levels, l => l.Name, levels.First(l => l.Value == (old?.LogLevel ?? "")));
        Number[] widths = [.. new[] { ("A quarter", 0.25), ("Half", 0.5), ("Three quarters", 0.75), ("Full width", 1.0) }
            .Select(w => new Number(w.Item1, Math.Max(1, Math.Round(columns * w.Item2)))).Reverse().DistinctBy(n => n.Value).Reverse()];
        _width = Numbers(widths, old?.ColumnSpan ?? Span(Kinds[0]), v => $"{v} of {columns} columns");
        _height = Numbers(Heights, old?.RowSpan ?? Kinds[0].Height, v => $"{v} rows");
        _add = new()
        {
            ItemsSource = _known.Keys.Order(StringComparer.CurrentCulture).ToList(), FilterMode = AutoCompleteFilterMode.Contains, MinimumPrefixLength = 0, PlaceholderText = "Type part of a name",
        };
        if (old is not null)
        {
            (_title.Text, _text.Text, _min.Text, _max.Text) = (old.Title, old.LogText, Text(old.Min), Text(old.Max));
            if (scope == Some) _chosen.AddRange(old.Match.Devices);
            _chosenRows.UnionWith(old.Instances);
        }

        _readingField = Ui.Field("Reading", _reading);
        _addField = Ui.Column(Ui.Field("Add a device", _add), _devices);
        _typeField = Ui.Field("Kind of device", _type);
        _siteField = Ui.Field("Site", _site);
        _rowsField = Ui.Field("Ports or rows", _rows, "Tick the ones to show. None ticked means all.");
        _periodField = Ui.Field("Period", _period);
        _textField = Ui.Field("Only messages that contain", _text);
        _levelField = Ui.Field("Level", _level);
        _limits = Pair(Ui.Field("Lowest value", _min), Ui.Field("Highest value", _max));

        var form = Ui.Column(Ui.Text(old is null ? "New pane" : "Change pane", 16, bold: true), Ui.Field("Show", _kind), _readingField, Ui.Field("Of", _scope), _addField, _typeField, _siteField,
            _rowsField, _levelField, _textField, _periodField, _limits, Ui.Field("Title", _title), Pair(Ui.Field("Width", _width), Ui.Field("Height", _height)),
            Ui.Row(Ui.Button(old is null ? "Add to the page" : "Save pane", async () => _problem.Text = Missing() ?? await done(Result()) ?? "", primary: true), Ui.Button("Cancel", () => _ = done(null))), _problem);
        form.Margin = new(5, 0, 16, 12);
        var hint = Ui.Text("Preview", 12, Palette.Muted);
        hint.Margin = new(5, 0);
        DockPanel.SetDock(hint, Dock.Top);
        var preview = new DockPanel { Margin = new(8, 0, 0, 0) };
        preview.Children.AddRange([hint, _preview]);
        Grid.SetColumn(preview, 1);
        var page = new Grid { ColumnDefinitions = new("360,*") };
        page.Children.AddRange([new ScrollViewer { Content = form }, preview]);
        Content = page;

        ShowReadings(old?.Metric);
        ShowDevices();
        _kind.SelectionChanged += (_, _) =>
        {
            if (_kind.SelectedItem is not Kind kind) return;
            _filling = true;
            ShowReadings((_reading.SelectedItem as Reading)?.Id);
            if (_old is null)
            {
                _width.SelectedItem = _width.Items.OfType<Number>().First(n => n.Value == Span(kind));
                _height.SelectedItem = _height.Items.OfType<Number>().First(n => n.Value == kind.Height);
            }
            _filling = false;
            Show();
        };
        foreach (var box in new[] { _reading, _scope, _type, _site, _period, _level, _height }) box.SelectionChanged += (_, _) => Show();
        foreach (var box in new[] { _title, _text, _min, _max }) box.TextChanged += (_, _) => Show();
        _add.SelectionChanged += (_, _) =>
        {
            if (_add.SelectedItem is not string label || !_known.TryGetValue(label, out var id)) return;
            if (!_chosen.Contains(id)) _chosen.Add(id);
            ShowDevices();
            Show();
            Dispatcher.UIThread.Post(() => (_add.SelectedItem, _add.Text) = (null, ""));   // the box is still busy with this choice
        };
        _filling = false;
        Show();
    }

    private static Grid Pair(Control left, Control right)
    {
        var grid = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 8 };
        Grid.SetColumn(right, 1);
        grid.Children.AddRange([left, right]);
        return grid;
    }

    private static string Text(double? value) => value?.ToString("0.###", CultureInfo.CurrentCulture) ?? "";
    private static double? Value(TextBox box) => double.TryParse(box.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) ? value : null;
    private int Span(Kind kind) => Math.Max(1, (int)Math.Round(_columns * kind.Width));
    private IEnumerable<DeviceTypeDef> UsedTypes() => _state.Config.DeviceTypes.Where(t => _state.Devices.Values.Any(d => d.Type == t.Id));

    /// <summary>A copied page can have a size that is not in the list.</summary>
    private static ComboBox Numbers(Number[] choices, double selected, Func<double, string> other)
    {
        if (choices.All(c => c.Value != selected)) choices = [.. choices, new(other(selected), selected)];
        return Ui.Choice(choices, n => n.Name, choices.First(c => c.Value == selected));
    }

    /// <summary>A page from the files can choose devices in ways that this form does not offer. They are kept.</summary>
    private static string ScopeOf(MatchDef m) => (m.Types.Count, m.Sites.Count, m.Tags.Count, m.Devices.Count) switch
    {
        (0, 0, 0, 0) => All, (1, 0, 0, 0) => OneType, (0, 1, 0, 0) => OneSite, (0, 0, 0, _) when !m.Devices.Any(d => d.Contains('*')) => Some, _ => Kept,
    };

    private WidgetType Type => ((Kind)_kind.SelectedItem!).Type;
    private string Scope => ((Option)_scope.SelectedItem!).Value;

    private MatchDef Match() => Scope switch
    {
        Some => new() { Devices = [.. _chosen] },
        OneType => new() { Types = _type.SelectedItem is Option t ? [t.Value] : [] },
        OneSite => new() { Sites = _site.SelectedItem is Option s ? [s.Value] : [] },
        Kept => _old!.Match,
        _ => new(),
    };

    private WidgetDef Result()
    {
        // Settings that this form does not show stay as they were.
        var w = _old is null ? new() : JsonSerializer.Deserialize<WidgetDef>(JsonSerializer.Serialize(_old, NmsJson.Options), NmsJson.Options)!;
        w.Type = Type;
        w.Match = Match();
        w.Metric = w.NeedsMetric() ? (_reading.SelectedItem as Reading)?.Id : null;
        w.Instances = w.NeedsMetric() && _reading.SelectedItem is Reading { Table: true } ? [.. _chosenRows.OrderBy(r => r.Length).ThenBy(r => r, StringComparer.Ordinal)] : [];
        w.RangeMinutes = ((Number)_period.SelectedItem!).Value;
        w.LogText = w.Type == WidgetType.Logs && !string.IsNullOrWhiteSpace(_text.Text) ? _text.Text.Trim() : null;
        w.LogLevel = w.Type == WidgetType.Logs && _level.SelectedItem is Option { Value.Length: > 0 } level ? level.Value : null;
        (w.Min, w.Max) = w.Type is WidgetType.Chart or WidgetType.Gauge ? (Value(_min), Value(_max)) : (null, null);
        (w.ColumnSpan, w.RowSpan) = ((int)((Number)_width.SelectedItem!).Value, (int)((Number)_height.SelectedItem!).Value);
        w.Title = string.IsNullOrWhiteSpace(_title.Text) ? Suggested() : _title.Text.Trim();
        return w;
    }

    private string Suggested()
    {
        var name = Type switch
        {
            WidgetType.AlarmList => "", WidgetType.Topology => "Network", WidgetType.DeviceOverview => "Devices", WidgetType.Logs => "Log messages",
            _ => (_reading.SelectedItem as Reading)?.Name ?? "",
        };
        return name.Length > 0 && Scope == Some && _chosen.Count == 1 ? $"{name}, {NameOf(_chosen[0])}" : name;
    }

    private string NameOf(string device) => _state.Devices.GetValueOrDefault(device)?.Name ?? device;

    private string? Missing()
    {
        var w = Result();
        var (least, most) = w.Type == WidgetType.Gauge ? (w.Min ?? 0, w.Max ?? 100) : (w.Min, w.Max);
        return w.NeedsMetric() && w.Metric is null ? "Choose a reading."
            : Scope == Some && _chosen.Count == 0 ? "Choose at least one device."
            : _limits.IsVisible && new[] { _min, _max }.Any(b => !string.IsNullOrWhiteSpace(b.Text) && Value(b) is null) ? "The lowest and highest value must be numbers."
            : least >= most ? "The lowest value must be below the highest one."
            : null;
    }

    private void ShowReadings(string? selected)
    {
        // A line between states such as "up" and "down" would mean nothing, and without history there is nothing to draw.
        bool Fits(MetricDef m) => Type switch { WidgetType.Chart => m.Kind != MetricKind.State && m.History, WidgetType.Gauge => m.Kind != MetricKind.State, _ => true };
        var readings = UsedTypes().SelectMany(t => t.Metrics).Where(m => Fits(m) || _old?.Type == Type && m.Id == _old.Metric).DistinctBy(m => m.Id)
            .Select(m => (Metric: m, Name: m.Name.Length > 0 ? m.Name : m.Id))
            .Select(x => new Reading(x.Metric.Id, x.Name, x.Name + (x.Metric.Kind != MetricKind.State && x.Metric.Unit.Length > 0 ? $" ({x.Metric.Unit})" : ""), x.Metric.Table))
            .OrderBy(r => r.Name, StringComparer.CurrentCulture).ToList();
        if (_old?.Metric is { } gone && _old.Type == Type && readings.All(r => r.Id != gone)) readings.Add(new(gone, gone, gone, _old.Instances.Count > 0));
        _reading.ItemsSource = readings;
        _reading.SelectedItem = readings.FirstOrDefault(r => r.Id == selected);
    }

    private void ShowDevices()
    {
        _devices.Children.Clear();
        foreach (var id in _chosen)
        {
            var chip = Ui.Button($"{NameOf(id)}  \u00d7", () =>
            {
                _chosen.Remove(id);
                ShowDevices();
                Show();
            });
            chip.Margin = new(0, 0, 6, 6);
            AutomationProperties.SetName(chip, $"Remove {NameOf(id)}");
            _devices.Children.Add(chip);
        }
    }

    /// <summary>The rows are known once the readings arrive, and some can appear later.</summary>
    private void ShowRows()
    {
        var table = _readingField.IsVisible && _reading.SelectedItem is Reading { Table: true } r ? r : null;
        List<string> rows = table is null ? [] : [.. _state.Matching(Match()).SelectMany(d => d.Values).Where(v => v.Metric == table.Id && v.Instance.Length > 0).Select(v => v.Instance)
            .Concat(_chosenRows).Distinct().OrderBy(i => i.Length).ThenBy(i => i, StringComparer.Ordinal).Take(200)];
        _rowsField.IsVisible = rows.Count > 0;
        if (rows.SequenceEqual(_shownRows)) return;
        _shownRows = rows;
        _rows.Children.Clear();
        foreach (var row in rows)
        {
            var box = new CheckBox { Content = row, IsChecked = _chosenRows.Contains(row), MinWidth = 76 };
            box.IsCheckedChanged += (_, _) =>
            {
                if (box.IsChecked == true) _chosenRows.Add(row);
                else _chosenRows.Remove(row);
                Show();
            };
            _rows.Children.Add(box);
        }
    }

    /// <summary>Shows the fields that fit the choices, and the pane as it will look.</summary>
    private void Show()
    {
        if (_filling) return;
        var type = Type;
        _readingField.IsVisible = type is WidgetType.Chart or WidgetType.Gauge or WidgetType.Table or WidgetType.Stat;
        (_addField.IsVisible, _typeField.IsVisible, _siteField.IsVisible) = (Scope == Some, Scope == OneType, Scope == OneSite);
        _levelField.IsVisible = _textField.IsVisible = type == WidgetType.Logs;
        _periodField.IsVisible = type is WidgetType.Chart or WidgetType.Logs;
        _limits.IsVisible = type is WidgetType.Chart or WidgetType.Gauge;
        (_min.PlaceholderText, _max.PlaceholderText) = type == WidgetType.Gauge ? ("0", "100") : ("Automatic", "Automatic");
        _title.PlaceholderText = Suggested() is { Length: > 0 } suggested ? suggested : "No title";
        ShowRows();

        var widget = Result();
        if ($"{widget.Type}/{widget.Metric}" is var wanted && wanted != _watched)
        {
            _watched = wanted;
            _watch(widget);
        }

        // Typing in the title must not load the history again for every letter.
        var missing = Missing();
        var title = widget.Title;
        widget.Title = "";
        var now = missing + JsonSerializer.Serialize(widget, NmsJson.Options);
        widget.Title = title;
        if (now == _previewed && _preview.Content is Border { Tag: TextBlock heading })
        {
            heading.Text = title;
            return;
        }
        _previewed = now;
        _live = null;
        if (missing is not null)
        {
            _preview.Content = Ui.Card(Ui.Text($"{missing} The preview then appears here.", 13, Palette.Muted));
            return;
        }
        var content = Dashboard.Create(_state, widget);
        content.IsHitTestVisible = false;
        _live = content as ILive;
        var name = Ui.Text(title, 14, Palette.Muted, bold: true);
        name.Margin = new(0, 0, 0, 8);
        DockPanel.SetDock(name, Dock.Top);
        var inner = new DockPanel();
        inner.Children.AddRange([name, content]);
        var card = Ui.Card(inner);
        (card.Tag, card.Height, card.VerticalAlignment) = (name, 150 * Math.Min(4, widget.RowSpan) + 30, VerticalAlignment.Top);
        _preview.Content = card;
    }

    public void Refresh()
    {
        ShowRows();
        _live?.Refresh();
    }
}
