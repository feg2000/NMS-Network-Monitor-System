using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Desktop.Views;

/// <summary>The newest log messages of some devices, as a part of a dashboard.</summary>
public sealed class LogList : UserControl, ILive
{
    private const int MaxLines = 200;
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(10);

    private readonly AppState _state;
    private readonly WidgetDef _widget;
    private readonly ListBox _list = new() { Background = Brushes.Transparent };
    private readonly TextBlock _note = Ui.Text("Loading...", 12, Palette.Muted);
    private List<EventItem> _shown = [];
    private DateTime _next;

    public LogList(AppState state, WidgetDef widget)
    {
        (_state, _widget) = (state, widget);
        MinHeight = 100;
        _list.ItemTemplate = new FuncDataTemplate<EventItem>((e, _) => e is null ? new Panel() : Line(e));
        _list.ContainerPrepared += (_, e) => e.Container.SetValue(PaddingProperty, new(4, 1));
        var page = new DockPanel();
        DockPanel.SetDock(_note, Dock.Top);
        page.Children.AddRange([_note, _list]);
        Content = page;
        AttachedToVisualTree += (_, _) => Refresh();
    }

    public void Refresh()
    {
        if (DateTime.UtcNow < _next) return;
        _next = DateTime.UtcNow + Every;
        _ = AppState.Try(Load, message => Note(message));
    }

    private async Task Load()
    {
        var all = _widget.Match is { Types.Count: 0, Sites.Count: 0, Tags.Count: 0, Devices.Count: 0 };
        var now = DateTimeOffset.UtcNow;
        var level = _widget.LogLevel is { } name ? Array.IndexOf(LogText.Levels, name) : -1;
        var page = await _state.Client.GetEventsAsync(new()
        {
            Kinds = [EventKind.Log], From = now.AddMinutes(-_widget.RangeMinutes), To = now.AddMinutes(1), Limit = MaxLines, Search = _widget.LogText,
            Devices = all ? null : [.. _state.Matching(_widget.Match).Select(d => d.Id)], LogLevel = level < 0 ? null : level,
        });
        Note(page.Items.Count == 0 ? "No messages in this period." : page.More ? $"The newest {MaxLines} messages" : "");

        // Setting the same lines again would lose the place where someone is reading.
        if (page.Items.Select(Key).SequenceEqual(_shown.Select(Key))) return;
        _shown = page.Items;
        _list.ItemsSource = _shown;
    }

    private static (DateTimeOffset, string, string, int) Key(EventItem e) => (e.Time, e.Device, e.Text, e.Count);

    private void Note(string text)
    {
        _note.Text = text;
        _note.IsVisible = text.Length > 0;
    }

    /// <summary>How urgent a log message is, in words and as a colour. Null for everything else.</summary>
    public static (string Name, IBrush Color)? Level(EventItem e) => e is { Kind: EventKind.Log, Value: >= 0 and < 8 and var level }
        ? (LogText.Levels[(int)level], level <= 3 ? Palette.Down : level == 4 ? Palette.Series[1] : Palette.Muted) : null;

    private Control Line(EventItem e)
    {
        var (level, color) = Level(e) ?? ("", Palette.Muted);
        var time = e.Time.ToLocalTime();
        var grid = new Grid { ColumnDefinitions = new("125,70,130,*") };
        Control[] cells =
        [
            Ui.Text(time.ToString(time.Date == DateTime.Today ? "T" : "g", CultureInfo.CurrentCulture), 12, Palette.Muted), Ui.Text(level, 12, color, bold: true),
            Ui.Text(_state.Devices.GetValueOrDefault(e.Device)?.Name ?? e.Device, 12, Palette.Muted), Ui.Text(e.Text + (e.Count > 1 ? $"  \u00d7 {e.Count}" : ""), 12),
        ];
        for (var i = 0; i < cells.Length; i++)
        {
            Grid.SetColumn(cells[i], i);
            grid.Children.Add(cells[i]);
        }
        return grid;
    }
}
