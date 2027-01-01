using System.Globalization;
using System.Text;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using NetworkMonitor.Core;

namespace NetworkMonitor.Desktop.Views;

/// <summary>What happened on one device or on all of them, for any period.</summary>
public sealed class EventsPage : UserControl
{
    private const int PageSize = 200, MaxExport = 50_000;
    private static readonly (string Name, double Days)[] Periods =
        [("Last hour", 1 / 24.0), ("Last 24 hours", 1), ("Last 7 days", 7), ("Last 30 days", 30), ("Last 90 days", 90), ("Choose dates", 0)];
    private static readonly (string Name, EventKind[] Kinds)[] Groups =
    [
        ("Alarms", [EventKind.AlarmRaised, EventKind.AlarmCleared, EventKind.AlarmAcknowledged]), ("Traps", [EventKind.Trap]), ("Logs", [EventKind.Log]),
        ("State changes", [EventKind.State]), ("Connection", [EventKind.Connection]), ("Settings", [EventKind.Change]),
    ];

    private readonly AppState _state;
    private readonly string? _device;
    private readonly ComboBox _period;
    private readonly CalendarDatePicker _from = new() { Width = 130 }, _to = new() { Width = 130 };
    private readonly TextBox _search = new() { PlaceholderText = "Search", Width = 200 };
    private readonly List<(CheckBox Box, EventKind[] Kinds)> _groups = [];
    private readonly ListBox _list = new() { Background = Brushes.Transparent };
    private readonly TextBlock _note = Ui.Text("", 13, Palette.Muted), _report = Ui.Text("", 13, Palette.Accent);
    private readonly Button _more;
    private readonly List<EventItem> _items = [];
    private EventQuery? _query;
    private int _request;

    public EventsPage(AppState state, string? device, Action? back)
    {
        (_state, _device) = (state, device);
        _period = Ui.Choice(Periods.Select(p => p.Name), p => p, Periods[device is null ? 1 : 2].Name);
        _more = Ui.Button("Show older", () => _ = Load(more: true));
        _more.IsVisible = false;
        _from.SelectedDate = DateTime.Today.AddDays(-1);
        _to.SelectedDate = DateTime.Today;
        var dates = Ui.Row(_from, Ui.Text("to", 13), _to);
        dates.IsVisible = false;

        var filters = new WrapPanel();
        foreach (var (name, kinds) in Groups)
        {
            var box = new CheckBox { Content = name, IsChecked = true, Margin = new(0, 0, 14, 0) };
            box.IsCheckedChanged += (_, _) => _ = Load();
            _groups.Add((box, kinds));
            filters.Children.Add(box);
        }
        _period.SelectionChanged += (_, _) =>
        {
            dates.IsVisible = _period.SelectedIndex == Periods.Length - 1;
            _ = Load();
        };
        _from.SelectedDateChanged += (_, _) => { if (dates.IsVisible) _ = Load(); };
        _to.SelectedDateChanged += (_, _) => { if (dates.IsVisible) _ = Load(); };
        _search.KeyDown += (_, e) => { if (e.Key == Key.Enter) _ = Load(); };

        var title = Ui.Text(device is null ? "Events" : $"Events of {NameOf(device)}", 20, bold: true);
        var top = back is null ? Ui.Row(title) : Ui.Row(Ui.Button("Back", back), title);
        var bar = Ui.Row(_period, dates, _search, Ui.Button("Search", () => _ = Load(), primary: true), Ui.Button("Export", () => _ = Export()));
        _report.IsVisible = false;
        var head = Ui.Column(top, bar, filters, _report);
        head.Margin = new(5, 0, 5, 8);
        var foot = Ui.Row(_more, _note);
        foot.Margin = new(5, 6);

        _list.ItemTemplate = new FuncDataTemplate<EventItem>((e, _) => e is null ? new Panel() : Line(e));
        var page = new DockPanel();
        DockPanel.SetDock(head, Dock.Top);
        DockPanel.SetDock(foot, Dock.Bottom);
        page.Children.AddRange([head, foot, _list]);
        Content = page;
        _ = Load();
    }

    public IReadOnlyList<EventItem> Items => _items;
    public void Report(string message)
    {
        _report.Text = message;
        _report.IsVisible = true;
    }

    private string NameOf(string device) => _state.Devices.GetValueOrDefault(device)?.Name ?? device;

    private EventQuery Query()
    {
        var now = DateTimeOffset.UtcNow;
        var days = Periods[Math.Max(0, _period.SelectedIndex)].Days;
        var first = _from.SelectedDate ?? DateTime.Today;
        var last = _to.SelectedDate ?? DateTime.Today;
        if (last < first) (first, last) = (last, first);
        return new()
        {
            Device = _device, Search = _search.Text, Limit = PageSize,
            From = days > 0 ? now.AddDays(-days) : new DateTimeOffset(DateTime.SpecifyKind(first.Date, DateTimeKind.Local)),
            To = days > 0 ? now.AddSeconds(5) : new DateTimeOffset(DateTime.SpecifyKind(last.Date.AddDays(1), DateTimeKind.Local)),
            Kinds = _groups.All(g => g.Box.IsChecked == true) ? [] : [.. _groups.Where(g => g.Box.IsChecked == true).SelectMany(g => g.Kinds)],
        };
    }

    private async Task Load(bool more = false)
    {
        // An older answer must not replace a newer one.
        var request = ++_request;
        if (!more)
        {
            _query = Query();
            _items.Clear();
        }
        if (_groups.All(g => g.Box.IsChecked != true))
        {
            Show(false, "Choose at least one kind of event.");
            return;
        }
        _note.Text = "Loading...";
        await AppState.Try(async () =>
        {
            var page = await _state.Client.GetEventsAsync(_query! with { Offset = _items.Count });
            if (request != _request) return;
            _items.AddRange(page.Items);
            Show(page.More, _items.Count == 0 ? "Nothing happened in this period." : $"{_items.Count} events shown");
        }, message => _note.Text = message);
    }

    private void Show(bool more, string note)
    {
        _list.ItemsSource = _items.ToList();
        _more.IsVisible = more;
        _note.Text = note;
    }

    /// <summary>Alarms already have an alert, and settings changes are made by people.</summary>
    private bool CanAlert(EventItem e) => _state.Role >= Role.Engineer && _state.Devices.ContainsKey(e.Device)
        && e is { Kind: EventKind.State or EventKind.Connection, Value: not null } or { Kind: EventKind.Trap, Source.Length: > 0 } or { Kind: EventKind.Log, Detail: not null };

    private static (string Name, IBrush Color) Kind(EventKind kind) => kind switch
    {
        EventKind.AlarmRaised => ("Alarm", Palette.Down), EventKind.AlarmCleared => ("Recovered", Palette.Ok),
        EventKind.AlarmAcknowledged => ("Acknowledged", Palette.Accent), EventKind.Trap => ("Trap", Palette.Series[4]),
        EventKind.Connection => ("Connection", Palette.Series[1]), EventKind.State => ("State", Palette.Series[0]), _ => ("Settings", Palette.Muted),
    };

    private Control Line(EventItem e)
    {
        var (kind, color) = Kind(e.Kind);
        if (e is { Kind: EventKind.Log, Value: >= 0 and < 8 and var level })
            (kind, color) = ($"Log, {LogText.Levels[(int)level]}", level <= 3 ? Palette.Down : level == 4 ? Palette.Series[1] : Palette.Muted);
        if (e is { Kind: EventKind.AlarmRaised, Severity: not null }) color = _state.SeverityBrush(e.Severity);
        var text = Ui.Text(e.Text + (e.User is { Length: > 0 } ? $" (by {e.User})" : "") + (e.Count > 1 && e.LastTime is { } last
            ? $"  \u00d7 {e.Count} until {last.ToLocalTime().ToString("T", CultureInfo.CurrentCulture)}" : ""), 13);
        if (e.Detail is { Count: > 0 }) ToolTip.SetTip(text, string.Join('\n', e.Detail.Select(d => $"{d.Key} = {d.Value}")));

        var grid = new Grid { ColumnDefinitions = new(_device is null ? "150,110,200,*,Auto" : "150,110,0,*,Auto"), MinHeight = 28 };
        List<Control> cells =
        [
            Ui.Text(e.Time.ToLocalTime().ToString("G", CultureInfo.CurrentCulture), 12, Palette.Muted), Ui.Text(kind, 12, color, bold: true),
            Ui.Text(e.Device.Length > 0 ? NameOf(e.Device) : "", 12, Palette.Muted), text,
        ];
        if (CanAlert(e))
            cells.Add(Ui.Button("Create alert", () => _state.OpenAlert?.Invoke(new(e.Device) { Event = e })));
        for (var i = 0; i < cells.Count; i++)
        {
            Grid.SetColumn(cells[i], i);
            grid.Children.Add(cells[i]);
        }
        return grid;
    }

    private async Task Export()
    {
        if (_query is not { } query || TopLevel.GetTopLevel(this) is not { } top) return;
        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = $"events-{DateTime.Now:yyyy-MM-dd}.csv", FileTypeChoices = [new("CSV file") { Patterns = ["*.csv"] }],
        });
        if (file is null) return;
        await AppState.Try(async () =>
        {
            var items = new List<EventItem>();
            EventPage page;
            do
            {
                page = await _state.Client.GetEventsAsync(query with { Offset = items.Count, Limit = 1000 });
                items.AddRange(page.Items);
                _note.Text = $"Exporting, {items.Count} events so far...";
            } while (page.More && items.Count < MaxExport);
            await using var stream = await file.OpenWriteAsync();
            stream.SetLength(0);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(true));
            await writer.WriteAsync(ToCsv(items, NameOf));
            _note.Text = $"Exported {items.Count} events." + (page.More ? " There are more; choose a shorter period to get them all." : "");
        }, message => _note.Text = message);
    }

    public static string ToCsv(IEnumerable<EventItem> items, Func<string, string> nameOf)
    {
        // A text from a device that starts like a formula must not be run by a spreadsheet program.
        static string Cell(string? text)
        {
            text ??= "";
            if (text.Length > 0 && "=+-@\t\r".Contains(text[0])) text = "'" + text;
            return $"\"{text.Replace("\"", "\"\"")}\"";
        }

        var csv = new StringBuilder("Time,Device,Kind,Text,Count,Last time,Severity,User,Details\r\n");
        foreach (var e in items)
            csv.AppendJoin(',', new[]
            {
                e.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), e.Device.Length > 0 ? nameOf(e.Device) : "", e.Kind.ToString(), e.Text,
                e.Count.ToString(CultureInfo.InvariantCulture), e.LastTime?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), e.Severity, e.User,
                e.Detail is null ? "" : string.Join("; ", e.Detail.Select(d => $"{d.Key}={d.Value}")),
            }.Select(Cell)).Append("\r\n");
        return csv.ToString();
    }
}
