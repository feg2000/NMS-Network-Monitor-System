using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Desktop.Controls;

/// <summary>Line chart of one metric: stored history first, then live readings.</summary>
public sealed class HistoryChart : Control, ILive
{
    private const int MaxLines = 8;
    private const double Left = 52, Bottom = 22, LegendRow = 18;

    private readonly AppState _state;
    private readonly WidgetDef _widget;
    private readonly string _metric;
    private readonly Dictionary<(string Device, string Instance), List<HistoryPointView>> _lines = [];
    private string? _problem;
    private bool _loading = true;

    public HistoryChart(AppState state, WidgetDef widget)
    {
        (_state, _widget, _metric) = (state, widget, widget.Metric!);
        MinHeight = 170;
        ClipToBounds = true;
        AttachedToVisualTree += async (_, _) => await Load();
    }

    private async Task Load()
    {
        try
        {
            // Asking for more devices than can be drawn would only slow the screen down.
            var devices = _state.Matching(_widget.Match).Where(d => _state.TypeOf(d)?.Metrics.Any(m => m.Id == _metric) == true)
                .Select(d => d.Id).Take(MaxLines).ToList();
            if (devices.Count > 0)
                foreach (var s in (await _state.Client.GetHistoryAsync(_metric, devices, _widget.RangeMinutes)).Where(s => _widget.Shows(s.Instance)))
                    _lines[(s.Device, s.Instance)] = s.Points;
            _problem = null;
        }
        catch (ApiException ex) { _problem = ex.Message; }
        _loading = false;
        Refresh();
    }

    public void Refresh()
    {
        if (!_loading)
        {
            var oldest = DateTimeOffset.UtcNow.AddMinutes(-_widget.RangeMinutes);
            foreach (var (d, v) in _state.Readings(_widget))
            {
                if (!_lines.TryGetValue((d.Id, v.Instance), out var points)) _lines[(d.Id, v.Instance)] = points = [];
                if (points.Count == 0 || v.Time > points[^1].Time) points.Add(new(v.Time, v.Value, v.Value, v.Value));
            }
            foreach (var points in _lines.Values) points.RemoveAll(p => p.Time < oldest);
        }
        InvalidateVisual();
    }

    private static FormattedText Label(string text, IBrush color, double size = 11) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, size, color);

    public override void Render(DrawingContext c)
    {
        var lines = _lines.Where(l => l.Value.Count > 0).OrderBy(l => l.Key.Device, StringComparer.Ordinal).ThenBy(l => l.Key.Instance, StringComparer.Ordinal).ToList();
        if (lines.Count == 0)
        {
            c.DrawText(Label(_problem ?? (_loading ? "Loading..." : "No readings in this period."), Palette.Muted, 13), new(4, 4));
            return;
        }
        var shown = lines.Take(MaxLines).ToList();
        var definition = _state.Metric(_state.Devices.GetValueOrDefault(shown[0].Key.Device), _metric);

        // Lay out the legend first, because it decides how much room the plot has.
        var legend = new List<(FormattedText Text, Point At, IBrush Color)>();
        var (x, y) = (Left, 0.0);
        for (var i = 0; i < shown.Count; i++)
        {
            var key = shown[i].Key;
            var name = (_state.Devices.GetValueOrDefault(key.Device)?.Name ?? key.Device) + (key.Instance.Length > 0 ? $" {key.Instance}" : "");
            var text = Label(name, Palette.Text);
            if (x > Left && x + text.Width + 24 > Bounds.Width) (x, y) = (Left, y + LegendRow);
            legend.Add((text, new(x, y), Palette.Series[i]));
            x += text.Width + 30;
        }
        if (lines.Count > shown.Count)
        {
            if (x + 80 > Bounds.Width) (x, y) = (Left, y + LegendRow);
            legend.Add((Label($"and {lines.Count - shown.Count} more", Palette.Muted), new(x - 16, y), Brushes.Transparent));
        }

        var plot = new Rect(Left, y + LegendRow + 6, Math.Max(10, Bounds.Width - Left - 6), Math.Max(10, Bounds.Height - y - LegendRow - 6 - Bottom));
        var low = _widget.Min ?? shown.Min(l => l.Value.Min(p => p.Min));
        var high = _widget.Max ?? shown.Max(l => l.Value.Max(p => p.Max));
        if (high - low < 1e-9) (low, high) = (low - 1, high + 1);
        else if (_widget.Min is null && _widget.Max is null) (low, high) = (low - (high - low) * 0.05, high + (high - low) * 0.05);

        var end = DateTimeOffset.UtcNow;
        var start = end.AddMinutes(-_widget.RangeMinutes);
        var grid = new Pen(Palette.Line, 1);
        for (var i = 0; i <= 4; i++)
        {
            var at = plot.Bottom - plot.Height * i / 4;
            c.DrawLine(grid, new(plot.Left, at), new(plot.Right, at));
            var text = Label(DeviceRules.Format(definition, low + (high - low) * i / 4, withUnit: false), Palette.Muted);
            c.DrawText(text, new(plot.Left - text.Width - 6, at - text.Height / 2));
        }
        for (var i = 0; i <= 3; i++)
        {
            var time = (start + (end - start) * i / 3).ToLocalTime();
            var text = Label(time.ToString(_widget.RangeMinutes > 60 * 24 ? "g" : "t", CultureInfo.CurrentCulture), Palette.Muted);
            c.DrawText(text, new(Math.Min(plot.Left + plot.Width * i / 3, plot.Right - text.Width), plot.Bottom + 5));
        }

        foreach (var (text, at, color) in legend)
        {
            c.FillRectangle(color, new(at.X, at.Y + 5, 12, 4));
            c.DrawText(text, new(at.X + 16, at.Y));
        }

        Point Place(HistoryPointView p) => new(plot.Left + plot.Width * ((p.Time - start) / (end - start)), plot.Bottom - plot.Height * ((p.Avg - low) / (high - low)));
        using (c.PushClip(plot))
            for (var i = 0; i < shown.Count; i++)
            {
                var geometry = new StreamGeometry();
                using (var g = geometry.Open())
                {
                    g.BeginFigure(Place(shown[i].Value[0]), false);
                    foreach (var p in shown[i].Value.Skip(1)) g.LineTo(Place(p));
                    g.EndFigure(false);
                }
                c.DrawGeometry(null, new Pen(Palette.Series[i], 1.8), geometry);
            }
    }
}

/// <summary>One bar per device and row, with the value written beside it.</summary>
public sealed class GaugeBars : Control, ILive
{
    private const double Cell = 230, Row = 46;
    private readonly AppState _state;
    private readonly WidgetDef _widget;
    private List<(DeviceStatus Device, MetricValue Value)> _values = [];

    public GaugeBars(AppState state, WidgetDef widget) => (_state, _widget) = (state, widget);

    public void Refresh()
    {
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size available)
    {
        _values = [.. _state.Readings(_widget)];
        var width = double.IsInfinity(available.Width) ? 800 : available.Width;
        return new(width, Math.Ceiling(_values.Count / Math.Max(1, Math.Floor(width / Cell))) * Row);
    }

    public override void Render(DrawingContext c)
    {
        var columns = Math.Max(1, (int)(Bounds.Width / Cell));
        var width = Bounds.Width / columns;
        var (min, max) = (_widget.Min ?? 0, _widget.Max ?? 100);
        for (var i = 0; i < _values.Count; i++)
        {
            var (d, v) = _values[i];
            var at = new Point(i % columns * width, i / columns * Row);
            FormattedText Label(string text, IBrush color) => new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, 12, color);
            c.DrawText(Label(d.Name + (v.Instance.Length > 0 ? $" {v.Instance}" : ""), Palette.Text), at);
            var value = Label(d.Connected == true ? DeviceRules.Format(_state.Metric(d, v.Metric), v.Value) : "Disconnected", Palette.Text);
            c.DrawText(value, new(at.X + width - 16 - value.Width, at.Y));
            var bar = new Rect(at.X, at.Y + 19, width - 16, 9);
            c.DrawRectangle(Palette.PanelLight, null, new RoundedRect(bar, 4));
            var part = Math.Clamp((v.Value - min) / (max - min), 0, 1);
            if (part > 0 && d.Connected == true)
                c.DrawRectangle(_state.WorstAlarm(d.Id) is null ? Palette.Accent : _state.StatusBrush(d), null, new RoundedRect(bar.WithWidth(Math.Max(4, bar.Width * part)), 4));
        }
    }
}

/// <summary>A dashboard laid out from its configuration. People can change the heights of its parts.</summary>
public sealed class Dashboard : UserControl, ILive
{
    private sealed record Placed(WidgetDef Widget, Control Content, Border Card, int Row, int Column);

    private readonly List<ILive> _live = [];
    private readonly AppState _state;
    private readonly ViewDef _view;
    private readonly Func<WidgetDef, Control>? _tools;
    private PaneStack _stack = new();

    /// <param name="tools">While the page is being edited: what to show beside the title of each widget.</param>
    public Dashboard(AppState state, ViewDef view, Func<WidgetDef, Control>? tools = null)
    {
        (_state, _view, _tools) = (state, view, tools);
        Build();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        _stack.Viewport = e.NewSize.Height;
    }

    private void Build()
    {
        _live.Clear();
        var placed = Place();
        _stack = new() { Viewport = Bounds.Height };

        // Widgets beside each other form one part. A handle fits only where no widget reaches across.
        var parts = new List<List<Placed>>();
        var end = 0;
        foreach (var p in placed.OrderBy(p => p.Row).ThenBy(p => p.Column))
        {
            if (parts.Count == 0 || p.Row >= end) parts.Add([]);
            parts[^1].Add(p);
            end = Math.Max(end, p.Row + p.Widget.RowSpan);
        }
        for (var i = 0; i < parts.Count; i++)
        {
            var (part, isLast, pane) = (parts[i], i == parts.Count - 1, $"{_view.Id}/{i + 1} of {parts.Count}");
            var fills = isLast && part.Any(p => p.Widget.Type is WidgetType.AlarmList or WidgetType.Topology or WidgetType.Chart or WidgetType.Logs);
            var height = isLast ? null : _state.Panes[pane];
            var rows = part.Max(p => p.Row + p.Widget.RowSpan) - part[0].Row;
            double least = part.Max(p => p.Widget.Type == WidgetType.AlarmList ? 190 : 150 * p.Widget.RowSpan);
            var grid = Arrange(part, rows, stretch: fills || height is not null);
            _stack.Add(grid, height, fills ? least : null, isLast ? null : wanted =>
            {
                _state.Panes.Set(pane, wanted);
                Build();
            });
        }
        Content = new ScrollViewer { Content = _stack, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    }

    /// <summary>Widgets flow left to right into the first free space, like words on a page.</summary>
    private List<Placed> Place()
    {
        var placed = new List<Placed>();
        var taken = new HashSet<(int Row, int Column)>();
        foreach (var w in _view.Widgets)
        {
            var (row, column) = (0, 0);
            bool Free(int r, int c) => c + w.ColumnSpan <= _view.Columns
                && Enumerable.Range(r, w.RowSpan).All(y => Enumerable.Range(c, w.ColumnSpan).All(x => !taken.Contains((y, x))));
            while (!Free(row, column))
                if (++column >= _view.Columns) (row, column) = (row + 1, 0);
            for (var y = row; y < row + w.RowSpan; y++)
                for (var x = column; x < column + w.ColumnSpan; x++) taken.Add((y, x));

            var content = Create(_state, w);
            _live.Add((ILive)content);
            Control inner = w.Type is WidgetType.DeviceOverview or WidgetType.Gauge
                ? new ScrollViewer { Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled } : content;
            inner.IsHitTestVisible = _tools is null;   // a click while editing must not open a device
            placed.Add(new(w, content, Ui.Card(inner, w.Title, _tools?.Invoke(w)), row, column));
        }
        return placed;
    }

    /// <param name="stretch">The height is given, so the widgets share it instead of asking for their own.</param>
    private Grid Arrange(List<Placed> part, int rows, bool stretch)
    {
        var grid = new Grid { ClipToBounds = true };
        for (var i = 0; i < _view.Columns; i++) grid.ColumnDefinitions.Add(new(1, GridUnitType.Star));
        for (var i = 0; i < rows; i++) grid.RowDefinitions.Add(new(stretch ? GridLength.Star : GridLength.Auto));
        foreach (var (w, content, card, row, column) in part)
        {
            Grid.SetRow(card, row - part[0].Row);
            Grid.SetColumn(card, column);
            Grid.SetRowSpan(card, w.RowSpan);
            Grid.SetColumnSpan(card, w.ColumnSpan);
            if (stretch) content.MinHeight = 0;
            else if (w.RowSpan > 1 && w.Type is WidgetType.Chart or WidgetType.Topology or WidgetType.Logs) card.MinHeight = 150 * w.RowSpan;
            if (content is Views.AlarmList alarms) alarms.Fill = stretch;
            if (content is Views.LogList logs) logs.MaxHeight = stretch ? double.PositiveInfinity : 150 * w.RowSpan - 40;
            grid.Children.Add(card);
        }
        return grid;
    }

    public static Control Create(AppState state, WidgetDef w) => w.Type switch
    {
        WidgetType.DeviceOverview => new DeviceOverview(state, w),
        WidgetType.Topology => new TopologyDiagram(state, w),
        WidgetType.Chart => new HistoryChart(state, w),
        WidgetType.Gauge => new GaugeBars(state, w),
        WidgetType.AlarmList => new Views.AlarmList(state, w.Match, compact: true),
        WidgetType.Logs => new Views.LogList(state, w),
        _ => new ReadingTable(state, w),
    };

    public void Refresh()
    {
        foreach (var part in _live) part.Refresh();
    }
}

/// <summary>Readings as text: a table with one line per reading, or one large number for a "stat" widget.</summary>
public sealed class ReadingTable : UserControl, ILive
{
    private const int MaxRows = 200;
    private readonly AppState _state;
    private readonly WidgetDef _widget;

    public ReadingTable(AppState state, WidgetDef widget)
    {
        (_state, _widget) = (state, widget);
        Refresh();
    }

    /// <summary>An unused port that is down is normal, so it is not shown in red.</summary>
    private bool IsEmptyPort(DeviceStatus d, MetricValue v) =>
        _state.Config.AlarmRules.Any(r => r.SwitchPorts && r.AllConditions().Any(c => c.Metric == v.Metric))
        && !_state.Alarms.Any(a => a.Device == d.Id && a.Instance == v.Instance && a.ClearedAt is null)
        && !_state.Config.Links.Any(l => l.From == d.Id && PortNames.Same(l.FromPort, v.Instance) || l.To == d.Id && PortNames.Same(l.ToPort, v.Instance));

    public void Refresh()
    {
        var rows = _state.Readings(_widget).ToList();
        if (_widget.Type == WidgetType.Stat && rows.Count == 1)
        {
            Content = Ui.Text(DeviceRules.Format(_state.Metric(rows[0].Device, _widget.Metric!), rows[0].Value.Value), 30, bold: true);
            return;
        }

        var panel = new WrapPanel();
        foreach (var (d, v) in rows.Take(MaxRows))
        {
            var metric = _state.Metric(d, v.Metric);
            var health = metric?.States.GetValueOrDefault((int)v.Value)?.Health;
            var color = d.Connected != true ? Palette.Unknown
                : health == Health.Critical && IsEmptyPort(d, v) ? Palette.Unknown
                : health switch { Health.Ok => Palette.Ok, Health.Critical => Palette.Down, Health.Warning => Palette.Series[1], _ => Palette.Text };
            var line = Ui.Row(Ui.Text($"{d.Name} {v.Instance}".Trim(), 12, Palette.Muted), Ui.Text(DeviceRules.Format(metric, v.Value), 12, color, bold: true));
            line.Width = 220;
            line.Margin = new(0, 2);
            panel.Children.Add(line);
        }
        if (rows.Count == 0) panel.Children.Add(Ui.Text("No readings.", 13, Palette.Muted));
        if (rows.Count > MaxRows) panel.Children.Add(Ui.Text($"and {rows.Count - MaxRows} more", 12, Palette.Muted));
        Content = new ScrollViewer { Content = panel, MaxHeight = 150 * _widget.RowSpan + 60 };
    }
}
