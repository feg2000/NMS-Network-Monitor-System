using System.Globalization;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using NetworkMonitor.Core;

namespace NetworkMonitor.Desktop.Views;

/// <summary>The monitoring servers themselves: which ones work, and what each of them does.</summary>
public sealed class ServersPage : UserControl, ILive
{
    private readonly AppState _state;
    private readonly StackPanel _list = Ui.Column();
    private readonly TextBlock _summary = Ui.Text("", 14), _report = Ui.Text("", 13, Palette.Down);
    private List<NodeStatus> _shown = [];
    private string? _asking;

    public ServersPage(AppState state)
    {
        _state = state;
        var page = Ui.Column(Ui.Text("Servers", 20, bold: true), _summary, _list, _report,
            Ui.Text("The servers share the devices. When one fails, the others take over its devices within seconds. The app uses one server at a time and changes to the next one by itself.", 12, Palette.Muted));
        page.Margin = new(12);
        page.MaxWidth = 1100;
        page.HorizontalAlignment = HorizontalAlignment.Left;
        Content = new ScrollViewer { Content = page };
        Refresh();
    }

    /// <summary>How many of the servers that should be there are working, and whether that is all of them.</summary>
    public static (int Working, int Expected) Count(LiveUpdate? last) =>
        last?.Nodes is not { } nodes ? (0, 0) : (nodes.Count(n => n.State == ServerState.Working), nodes.Count(n => n.IsExpected(DateTimeOffset.UtcNow)));

    public static string Summary(LiveUpdate? last) => Count(last) switch
    {
        (_, 0) => "", (1, 1) => "1 server", var (working, expected) => $"{working} of {expected} servers",
    };

    public void Refresh()
    {
        var nodes = _state.Last?.Nodes ?? [];
        var (working, expected) = Count(_state.Last);
        (_summary.Text, _summary.Foreground) =
            expected == 0 ? ("Connecting", Palette.Muted)
            : working < expected ? (working == 1 ? "Only one server is working. If it fails too, nothing is monitored any more." : $"{working} of {expected} servers are working.", Palette.Series[1])
            : expected == 1 ? ("This is the only server. If it fails, nothing takes over.", Palette.Series[1])
            : (expected == 2 ? "Both servers are working." : $"All {expected} servers are working.", Palette.Ok);

        // The times change all the time. Drawing everything again would take away a button that someone is about to click.
        if (nodes.Count == _shown.Count && nodes.Zip(_shown).All(p => p.First with { LastSeen = null } == p.Second with { LastSeen = null })) return;
        Build(nodes);
    }

    private void Build(List<NodeStatus> nodes)
    {
        _shown = nodes;
        _list.Children.Clear();
        foreach (var n in nodes) _list.Children.Add(Line(n));
    }

    private Control Line(NodeStatus n)
    {
        var used = n.Id == _state.Last?.Node;
        string Since() => n.LastSeen?.ToLocalTime() is { } time ? " since " + time.ToString(time.Date == DateTime.Today ? "T" : "g", CultureInfo.CurrentCulture) : "";
        var (state, color, note) = n.State switch
        {
            ServerState.Working => ("Working", Palette.Ok, used ? "This app uses it." : ""),
            ServerState.NoLink => ("No connection", Palette.Series[1], $"It reports to the database, but {_state.Last?.Node} cannot reach it. Readings of its devices can be out of date. Check the firewall between the servers."),
            ServerState.Stopped => ("Stopped" + Since(), Palette.Unknown, "Someone stopped it. The others monitor its devices."),
            _ => ("Not responding" + Since(), Palette.Down, "The others monitor its devices."),
        };
        if (!n.SameConfig) note = $"{note} Its configuration files are different.".Trim();

        var dot = new Border { Width = 12, Height = 12, CornerRadius = new(6), Background = color, VerticalAlignment = VerticalAlignment.Center };
        var isLive = n.State is ServerState.Working or ServerState.NoLink;
        var grid = new Grid { ColumnDefinitions = new("26,200,250,110,110,*,Auto"), MinHeight = 34 };
        Control[] cells =
        [
            dot, Ui.Text(n.Id, 15, bold: true), Ui.Text(state, 13, color, bold: true), Ui.Text(isLive ? $"{n.Devices} device{(n.Devices == 1 ? "" : "s")}" : "", 13),
            Ui.Text(Version(n.Version), 13, Palette.Muted), Ui.Text(n.Url.TrimEnd('/'), 13, Palette.Muted), Remove(n, isLive),
        ];
        for (var i = 0; i < cells.Length; i++)
        {
            Grid.SetColumn(cells[i], i);
            grid.Children.Add(cells[i]);
        }
        var inner = Ui.Column(grid);
        if (note.Length > 0)
        {
            var text = Ui.Text(note, 12, Palette.Muted);
            text.Margin = new(26, 0, 0, 0);
            inner.Children.Add(text);
        }
        inner.Spacing = 2;
        return new Border { Background = Palette.Panel, CornerRadius = new(6), Padding = new(12, 8), BorderBrush = color, BorderThickness = new(4, 0, 0, 0), Child = inner };
    }

    private static string Version(string version) => System.Version.TryParse(version, out var v) ? $"Version {v.ToString(3)}" : "";

    /// <summary>A server that was replaced would otherwise stay in the list, and its alarm open.</summary>
    private Control Remove(NodeStatus n, bool isLive)
    {
        if (isLive || _state.Role < Role.Admin) return new Panel();
        void Ask(string? id)
        {
            _asking = id;
            Build(_shown);
        }
        return _asking == n.Id
            ? Ui.Row(Ui.Text("It will not come back?", 13), Ui.Button("Yes, remove", () => _ = AppState.Try(async () =>
            {
                await _state.Client.RemoveServerAsync(n.Id);
                (_asking, _report.Text) = (null, "");
                Build([.. _shown.Where(s => s.Id != n.Id)]);
            }, text => _report.Text = text)), Ui.Button("No", () => Ask(null)))
            : Ui.Button("Remove", () => Ask(n.Id));
    }
}
