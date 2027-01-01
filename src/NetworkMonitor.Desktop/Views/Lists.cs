using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Desktop.Views;

/// <summary>Alarms that are active, and below them those that recovered but that nobody has acknowledged yet. Side effects of a larger outage are hidden unless asked for.</summary>
public sealed class AlarmList : UserControl, ILive
{
    private sealed record Heading(string Text, string Hint, int Count, IBrush Color, List<Guid> Recovered);

    private readonly AppState _state;
    private readonly MatchDef _match;
    private readonly ListBox _list = new() { Background = Brushes.Transparent };
    private readonly TextBlock _note = Ui.Text("", 12, Palette.Muted);
    private readonly CheckBox _showSuppressed = new() { Content = "Show side effects of other alarms" };
    private List<Alarm> _shown = [];
    private Dictionary<Guid, int> _related = [];

    public AlarmList(AppState state, MatchDef match, bool compact)
    {
        (_state, _match) = (state, match);
        _list.ItemTemplate = new FuncDataTemplate<object>((item, _) => item switch { Alarm a => Line(a), Heading h => Title(h), _ => new Panel() });
        _list.ContainerPrepared += (_, e) => e.Container.SetValue(PaddingProperty, e.Index < _list.ItemCount && _list.Items[e.Index] is Heading ? new(0, e.Index == 0 ? 0 : 14, 0, 4) : new Thickness(12, 5));
        _list.SelectionChanged += (_, _) => { if (_list.SelectedItem is Heading) _list.SelectedItem = null; };
        var dock = new DockPanel();
        var top = compact ? new StackPanel() : Ui.Row(_showSuppressed);
        if (!compact) top.Margin = new(4, 0, 0, 8);
        _showSuppressed.IsCheckedChanged += (_, _) => Refresh();
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(_note, Dock.Bottom);
        _note.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) _note.IsVisible = _note.Text is { Length: > 0 }; };
        dock.Children.AddRange([top, _note, _list]);
        if (compact) Fill = false;
        Content = dock;
        Refresh();
    }

    /// <summary>Whether the list takes all the height it gets, or only what it needs up to a limit.</summary>
    public bool Fill { set => _list.MaxHeight = value ? double.PositiveInfinity : 340; }

    public void Refresh()
    {
        var all = _state.Alarms.Where(a => _match is { Types.Count: 0, Sites.Count: 0, Tags.Count: 0, Devices.Count: 0 }
            || _state.Devices.TryGetValue(a.Device, out var d) && DeviceRules.Matches(_match, d)).ToList();
        var hidden = _showSuppressed.IsChecked == true ? 0 : all.Count(a => a.Suppressed);
        var alarms = all.Where(a => _showSuppressed.IsChecked == true || !a.Suppressed)
            .OrderBy(a => a.ClearedAt is not null).ThenBy(a => a.AcknowledgedAt is not null)
            .ThenByDescending(a => _state.Rank(a.Severity)).ThenByDescending(a => a.RaisedAt).ToList();
        _note.Text = alarms.Count == 0 ? "No open alarms." + (hidden > 0 ? $" {hidden} side effects are hidden." : "")
            : hidden > 0 ? $"{hidden} side effects of these alarms are hidden." : "";
        DockPanel.SetDock(_note, alarms.Count == 0 ? Dock.Top : Dock.Bottom);
        var related = _state.Alarms.Where(a => a.PartOf is not null).GroupBy(a => a.PartOf!.Value).ToDictionary(g => g.Key, g => g.Count());
        if (alarms.SequenceEqual(_shown) && related.Count == _related.Count && related.All(r => _related.GetValueOrDefault(r.Key) == r.Value)) return;
        (_shown, _related) = (alarms, related);
        List<Alarm> active = [.. alarms.Where(a => a.ClearedAt is null)], recovered = [.. alarms.Where(a => a.ClearedAt is not null)];
        List<object> items = [];
        if (active.Count > 0) items.AddRange([new Heading("Active alarms", "", active.Count, _state.SeverityBrush(active.MaxBy(a => _state.Rank(a.Severity))!.Severity), []), .. active]);
        if (recovered.Count > 0) items.AddRange([new Heading("Recovered", "These ended by themselves. Acknowledge them once you have seen them.", recovered.Count, Palette.Ok, [.. recovered.Select(a => a.Id)]), .. recovered]);
        _list.ItemsSource = null;
        _list.ItemsSource = items;
    }

    /// <summary>A bar across the list, in the colour of the worst alarm below it.</summary>
    private Control Title(Heading h)
    {
        var count = new Border
        {
            Background = h.Color, CornerRadius = new(10), MinWidth = 24, Height = 20, Padding = new(7, 0), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = $"{h.Count}", FontSize = 12, FontWeight = FontWeight.Bold, Foreground = h.Color is ISolidColorBrush b ? Contrast(b.Color.ToString()) : Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };
        var bar = new DockPanel { MinHeight = 30 };

        // Only what is on the screen: an alarm that recovers in this moment has not been seen yet.
        if (h.Recovered.Count > 1 && _state.Role >= Role.Operator)
        {
            var all = Ui.Button($"Acknowledge all {h.Recovered.Count}", async () =>
                await AppState.Try(() => _state.Client.AcknowledgeAsync(h.Recovered), message => _note.Text = message), primary: true);
            DockPanel.SetDock(all, Dock.Right);
            bar.Children.Add(all);
        }
        var title = Ui.Row(Ui.Text(h.Text, 15, bold: true), count);
        DockPanel.SetDock(title, Dock.Left);
        var hint = Ui.Text(h.Hint, 12, Palette.Muted);
        (hint.Margin, hint.TextWrapping, hint.TextTrimming) = (new(8, 0), TextWrapping.NoWrap, TextTrimming.CharacterEllipsis);   // in a narrow pane
        bar.Children.AddRange([title, hint]);
        return new Border
        {
            Background = Palette.PanelLight, BorderBrush = h.Color, BorderThickness = new(4, 0, 0, 0), CornerRadius = new(4), Padding = new(12, 5), Child = bar,
        };
    }

    private Control Line(Alarm a)
    {
        var dock = new DockPanel { MinHeight = 34 };
        var (isActive, severityName) = (a.ClearedAt is null, _state.Severity(a.Severity)?.Name ?? a.Severity);
        var severity = new Border
        {
            Background = isActive ? _state.SeverityBrush(a.Severity) : Palette.Ok, CornerRadius = new(4), Width = 84, Height = 24, Margin = new(0, 0, 12, 0),
            Child = new TextBlock
            {
                Text = isActive ? severityName : "Recovered", FontSize = 12, FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Foreground = isActive ? Contrast(_state.Severity(a.Severity)?.Color) : Brushes.White,
            },
        };
        DockPanel.SetDock(severity, Dock.Left);

        var actions = Ui.Row(Ui.Button(ServerAlarms.Is(a.Device) ? "Show servers" : "Open device", () => _state.OpenDevice?.Invoke(a.Device)));
        if (a.AcknowledgedAt is not null) actions.Children.Insert(0, Ui.Text($"Acknowledged by {a.AcknowledgedBy}", 12, Palette.Muted));
        else if (_state.Role >= Role.Operator)
            actions.Children.Insert(0, Ui.Button("Acknowledge", async () =>
                await AppState.Try(() => _state.Client.AcknowledgeAsync(a.Id), message => _note.Text = message), primary: true));
        DockPanel.SetDock(actions, Dock.Right);

        string When(DateTimeOffset time) => time.ToLocalTime().ToString(time.ToLocalTime().Date == DateTime.Today ? "T" : "g", CultureInfo.CurrentCulture);
        var facts = Ui.Text("", 12, Palette.Muted);
        if (!isActive) facts.Inlines!.Add(new Run($"{severityName}. ") { Foreground = _state.SeverityBrush(a.Severity), FontWeight = FontWeight.SemiBold });
        facts.Inlines!.Add(new Run((a.ClearedAt is { } cleared ? $"Began {When(a.RaisedAt)}, recovered {When(cleared)}, after {Ui.Duration(cleared - a.RaisedAt)}" : $"Since {When(a.RaisedAt)}")
            + (_related.TryGetValue(a.Id, out var count) ? $", {count} side effect{(count == 1 ? "" : "s")}" : "") + (a.Suppressed ? ", side effect" : "")));
        if (a.Times > 1) facts.Inlines!.Add(new Run($".  Happened {a.Times} times since {When(a.FirstAt ?? a.RaisedAt)}") { Foreground = Palette.Series[1], FontWeight = FontWeight.SemiBold });
        var text = Ui.Column(Ui.Text(a.Message, 13), facts);
        text.Spacing = 0;
        dock.Children.AddRange([severity, actions, text]);
        return dock;
    }

    private static IBrush Contrast(string? color)
    {
        var c = Color.Parse(color ?? "#808080");
        return 0.299 * c.R + 0.587 * c.G + 0.114 * c.B > 150 ? Brushes.Black : Brushes.White;
    }
}

/// <summary>Searchable list of all devices. It works with the keyboard, unlike the drawings.</summary>
public sealed class DeviceList : UserControl, ILive
{
    private sealed record Item(string Id, string Name, string Status, IBrush Color, string Type, string Site, string Address, string Icon);

    private readonly AppState _state;
    private readonly MatchDef _match;
    private readonly TextBox _search = new() { PlaceholderText = "Search name, address, type or site", Width = 340 };
    private readonly TextBlock _count = Ui.Text("", 12, Palette.Muted);
    private readonly ListBox _list = new() { Background = Brushes.Transparent };
    private List<Item> _items = [];

    public DeviceList(AppState state, MatchDef match, Action addDevice)
    {
        (_state, _match) = (state, match);
        _search.TextChanged += (_, _) => Refresh();
        _list.ItemTemplate = new FuncDataTemplate<Item>((i, _) => i is null ? new Panel() : Line(i));
        _list.Tapped += (_, _) => Open();
        _list.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) Open(); };
        var top = Ui.Row(_search, _count);
        if (state.Role >= Role.Engineer) top.Children.Insert(1, Ui.Button("Add device", addDevice, primary: true));
        top.Margin = new(5, 0, 5, 8);
        var dock = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        dock.Children.AddRange([top, _list]);
        Content = dock;
        Refresh();
    }

    private void Open()
    {
        if (_list.SelectedItem is Item item) _state.OpenDevice?.Invoke(item.Id);
    }

    public void Refresh()
    {
        var words = (_search.Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var items = _state.Matching(_match)
            .Select(d => new Item(d.Id, d.Name, _state.StatusText(d), _state.StatusBrush(d), _state.TypeOf(d)?.Name ?? "Unknown type", _state.SiteName(d.Site), d.Address, d.Icon))
            .Where(i => words.All(w => $"{i.Name} {i.Id} {i.Address} {i.Type} {i.Site} {i.Status}".Contains(w, StringComparison.CurrentCultureIgnoreCase))).ToList();
        _count.Text = $"{items.Count} devices";
        if (items.SequenceEqual(_items)) return;
        var selected = (_list.SelectedItem as Item)?.Id;
        _items = items;
        _list.ItemsSource = items;
        _list.SelectedItem = items.FirstOrDefault(i => i.Id == selected);
    }

    private Control Line(Item i)
    {
        var grid = new Grid { ColumnDefinitions = new("34,2*,*,*,*,*"), MinHeight = 28 };
        Control[] cells =
        [
            new PathIcon { Data = _state.Icon(i.Icon), Foreground = i.Color, Width = 18, Height = 18, HorizontalAlignment = HorizontalAlignment.Left },
            Ui.Text(i.Name, 13, bold: true), Ui.Text(i.Status, 13, i.Color), Ui.Text(i.Type, 13, Palette.Muted), Ui.Text(i.Site, 13, Palette.Muted), Ui.Text(i.Address, 13, Palette.Muted),
        ];
        for (var n = 0; n < cells.Length; n++)
        {
            Grid.SetColumn(cells[n], n);
            grid.Children.Add(cells[n]);
        }
        return grid;
    }
}
