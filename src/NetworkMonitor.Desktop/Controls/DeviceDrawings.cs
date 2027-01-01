using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using NetworkMonitor.Core;
using NetworkMonitor.Core.Configuration;

namespace NetworkMonitor.Desktop.Controls;

/// <summary>Base for drawings in which devices can be clicked.</summary>
public abstract class DeviceDrawing : Control, ILive
{
    protected readonly AppState State;
    protected readonly List<(Rect Area, string Device)> Targets = [];
    private string? _hover;

    protected DeviceDrawing(AppState state)
    {
        State = state;
        ClipToBounds = true;
    }

    public virtual void Refresh() => InvalidateVisual();

    protected string? DeviceAt(Point p) => Targets.LastOrDefault(t => t.Area.Contains(p)).Device;

    /// <summary>Middle of a device's drawn area, for tests and keyboard helpers.</summary>
    public Point? CenterOf(string device) => Targets.Where(t => t.Device == device).Select(t => (Point?)t.Area.Center).FirstOrDefault();

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var device = DeviceAt(e.GetPosition(this));
        if (device == _hover) return;
        _hover = device;
        Cursor = device is null ? Cursor.Default : new Cursor(StandardCursorType.Hand);
        ToolTip.SetTip(this, device is not null && State.Devices.TryGetValue(device, out var d)
            ? $"{d.Name}\n{State.StatusText(d)}\n{State.TypeOf(d)?.Name ?? "Unknown type"}  {d.Address}"
                + (State.WorstAlarm(d.Id) is { } a ? $"\n{a.Message}" : "") + "\nClick for settings"
            : null);
        ToolTip.SetIsOpen(this, false);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.InitialPressMouseButton == MouseButton.Left && !e.Handled && DeviceAt(e.GetPosition(this)) is { } device) State.OpenDevice?.Invoke(device);
    }

    protected static FormattedText Text(string text, double size, IBrush color, double maxWidth = double.PositiveInfinity, bool bold = false)
    {
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily.Default, FontStyle.Normal, bold ? FontWeight.SemiBold : FontWeight.Normal), size, color) { MaxLineCount = 1 };
        if (!double.IsInfinity(maxWidth))
        {
            formatted.MaxTextWidth = Math.Max(1, maxWidth);
            formatted.Trimming = TextTrimming.CharacterEllipsis;
        }
        return formatted;
    }

    protected void DrawIcon(DrawingContext c, string icon, Rect area, IBrush color)
    {
        using (c.PushTransform(Matrix.CreateScale(area.Width / 24, area.Height / 24) * Matrix.CreateTranslation(area.X, area.Y)))
            c.DrawGeometry(color, null, State.Icon(icon));
    }
}

/// <summary>One tile per device, in groups. Only visible tiles are drawn, so thousands are no problem.</summary>
public sealed class DeviceOverview : DeviceDrawing
{
    private const double TileWidth = 210, TileHeight = 84, Gap = 8, HeadingHeight = 32;

    private sealed record Group(string Name, int Connected, int Total, double Top, List<DeviceStatus> Devices);

    private readonly WidgetDef _widget;
    private List<Group> _groups = [];
    private Rect _visible = new(0, 0, 4000, 4000);
    private int _columns = 1;

    public DeviceOverview(AppState state, WidgetDef widget) : base(state)
    {
        _widget = widget;
        EffectiveViewportChanged += (_, e) =>
        {
            _visible = e.EffectiveViewport;
            InvalidateVisual();
        };
    }

    public override void Refresh()
    {
        InvalidateMeasure();
        InvalidateVisual();
    }

    private IEnumerable<string> GroupsOf(DeviceStatus d) => _widget.GroupBy switch
    {
        DeviceGrouping.Site => [State.SiteName(d.Site)],
        DeviceGrouping.Type => [State.TypeOf(d)?.Name ?? "Unknown type"],
        DeviceGrouping.Tag => d.Tags.Count > 0 ? d.Tags : ["No tag"],
        DeviceGrouping.Status => [State.StatusText(d)],
        _ => ["All devices"],
    };

    protected override Size MeasureOverride(Size available)
    {
        var width = double.IsInfinity(available.Width) ? 1000 : available.Width;
        _columns = Math.Max(1, (int)((width + Gap) / (TileWidth + Gap)));
        var top = 0.0;
        _groups = [];
        foreach (var g in State.Matching(_widget.Match).Where(d => d.Enabled || _widget.ShowDisabled)
                     .SelectMany(d => GroupsOf(d).Select(name => (name, d))).GroupBy(x => x.name).OrderBy(g => g.Key, StringComparer.CurrentCulture))
        {
            var devices = g.Select(x => x.d).ToList();
            _groups.Add(new(g.Key, devices.Count(d => d.Connected == true), devices.Count(d => d.Type != ConfigValidator.UnmanagedType), top, devices));
            top += HeadingHeight + Math.Ceiling(devices.Count / (double)_columns) * (TileHeight + Gap) + Gap;
        }
        return new(width, top);
    }

    public override void Render(DrawingContext c)
    {
        Targets.Clear();
        c.FillRectangle(Brushes.Transparent, new(Bounds.Size));
        if (_groups.Count == 0) c.DrawText(Text("No devices match.", 14, Palette.Muted), new(4, 4));
        foreach (var g in _groups)
        {
            if (g.Top > _visible.Bottom) break;
            c.DrawText(Text(g.Name, 14, Palette.Text, bold: true), new(2, g.Top + 6));
            var offset = Text(g.Name, 14, Palette.Text, bold: true).Width + 14;
            c.DrawText(Text($"{g.Connected} of {g.Total} connected", 12, g.Connected < g.Total ? Palette.Down : Palette.Muted), new(offset, g.Top + 8));

            var start = Math.Max(0, (int)((_visible.Top - g.Top - HeadingHeight) / (TileHeight + Gap))) * _columns;
            for (var i = start; i < g.Devices.Count; i++)
            {
                var area = new Rect(i % _columns * (TileWidth + Gap), g.Top + HeadingHeight + i / _columns * (TileHeight + Gap), TileWidth, TileHeight);
                if (area.Top > _visible.Bottom) break;
                DrawTile(c, g.Devices[i], area);
            }
        }
    }

    private void DrawTile(DrawingContext c, DeviceStatus d, Rect area)
    {
        Targets.Add((area, d.Id));
        var color = State.StatusBrush(d);
        c.DrawRectangle(Palette.PanelLight, null, new RoundedRect(area, 5));
        c.DrawRectangle(color, null, new RoundedRect(new(area.X, area.Y, 5, area.Height), 5, 0, 0, 5));
        DrawIcon(c, d.Icon, new(area.X + 13, area.Y + 9, 28, 28), color);
        c.DrawText(Text(d.Name, 13, Palette.Text, area.Width - 56, bold: true), new(area.X + 49, area.Y + 7));
        c.DrawText(Text(State.StatusText(d), 12, color, area.Width - 56), new(area.X + 49, area.Y + 25));

        var lines = d.Connected == true
            ? _widget.TileMetrics.SelectMany(id => d.Values.Where(v => v.Metric == id).Take(1)
                .Select(v => $"{State.Metric(d, id)?.Name ?? id} {DeviceRules.Format(State.Metric(d, id), v.Value)}")).Take(2).ToList()
            : [d.LastSeen is { } seen ? "Last seen " + Ui.Age(seen) : d.Address];
        for (var i = 0; i < lines.Count; i++)
            c.DrawText(Text(lines[i], 12, Palette.Muted, area.Width - 22), new(area.X + 14, area.Y + 46 + i * 16));
    }
}

/// <summary>Draws devices and their links as a tree from the root switch, with extra links dashed. Devices without links are below it.</summary>
public sealed class TopologyDiagram : DeviceDrawing
{
    private const double StepX = 120, StepY = 150, Icon = 34, LegendHeight = 28;
    private readonly WidgetDef _widget;
    private readonly Dictionary<string, Point> _places = [];
    private readonly HashSet<LinkDef> _tree = [];
    private readonly Dictionary<LinkDef, (Point First, Point Second)> _curves = [];
    private readonly List<(string Port, Point At)> _ports = [];
    private string _drawnFor = "";
    private double? _looseTop;
    private double _zoom = 1;
    private Vector _pan;
    private Point? _press;
    private Vector _panAtPress;
    private bool _dragged, _fitted;

    public TopologyDiagram(AppState state, WidgetDef widget) : base(state)
    {
        _widget = widget;
        MinHeight = 260;
    }

    /// <summary>Port labels in the last drawing, for tests.</summary>
    public IReadOnlyList<(string Port, Point At)> PortLabels => _ports;

    private void Place()
    {
        var devices = State.Matching(_widget.Match).ToDictionary(d => d.Id);
        var links = State.Config.Links.Where(l => devices.ContainsKey(l.From) && devices.ContainsKey(l.To)).ToList();
        var stamp = State.Config.Version + string.Join('|', devices.Keys.Order());
        if (stamp == _drawnFor) return;
        _drawnFor = stamp;
        _places.Clear();
        _tree.Clear();
        _curves.Clear();
        _fitted = false;
        _looseTop = null;

        var neighbours = links.SelectMany(l => new[] { (At: l.From, Peer: l.To, Link: l), (At: l.To, Peer: l.From, Link: l) }).ToLookup(x => x.At);
        var children = new Dictionary<string, List<string>>();
        var next = 0.0;

        // Roots are devices without a known parent, those with most links first.
        foreach (var root in devices.Values.Where(d => neighbours[d.Id].Any())
                     .OrderBy(d => d.Parent is not null && devices.ContainsKey(d.Parent)).ThenByDescending(d => neighbours[d.Id].Count()))
        {
            if (_places.ContainsKey(root.Id)) continue;
            _places[root.Id] = default;
            var queue = new Queue<string>([root.Id]);
            while (queue.TryDequeue(out var id))
            {
                children[id] = [];
                foreach (var n in neighbours[id].OrderByDescending(n => neighbours[n.Peer].Count()))
                {
                    if (!_places.TryAdd(n.Peer, default)) continue;
                    _tree.Add(n.Link);
                    children[id].Add(n.Peer);
                    queue.Enqueue(n.Peer);
                }
            }
            Spread(root.Id, 0);
            next += 0.6;
        }
        foreach (var link in links.Where(l => !_tree.Contains(l))) _curves[link] = Route(_places[link.From], _places[link.To]);
        if (links.Count > 0) PlaceLoose([.. devices.Values.Where(d => !_places.ContainsKey(d.Id)).OrderBy(d => d.Name, StringComparer.CurrentCulture)]);

        double Spread(string id, int depth)
        {
            var kids = children[id];
            double x;
            if (kids.Count == 0) x = next++;
            else
            {
                var places = kids.Select(k => Spread(k, depth + 1)).ToList();
                x = (places[0] + places[^1]) / 2;
            }
            _places[id] = new(x * StepX, depth * StepY);
            return x;
        }
    }

    /// <summary>A device must not vanish only because nobody knows where its cable goes.</summary>
    private void PlaceLoose(List<DeviceStatus> devices)
    {
        if (devices.Count == 0) return;
        var (left, right) = (_places.Values.Min(p => p.X), _places.Values.Max(p => p.X));
        var top = _places.Values.Max(p => p.Y) + StepY;
        var columns = Math.Max((int)((right - left) / StepX) + 1, (int)Math.Ceiling(Math.Sqrt(devices.Count * 2)));
        var start = Math.Max(0, (left + right - (Math.Min(columns, devices.Count) - 1) * StepX) / 2);
        _looseTop = top;
        for (var i = 0; i < devices.Count; i++) _places[devices[i].Id] = new(start + i % columns * StepX, top + i / columns * StepY * 0.75);
    }

    /// <summary>
    /// Control points of a curve for a second path. It stays clear of other devices and their names, because
    /// a line that passes behind a device looks like a connection to it.
    /// </summary>
    private (Point First, Point Second) Route(Point a, Point b)
    {
        Vector across = b - a;
        var length = Math.Max(1, across.Length);
        var side = new Vector(-across.Y / length, across.X / length);
        if (side.Y < 0) side = -side;
        var area = new Rect(a, b).Normalize().Inflate(260);
        var obstacles = _places.Values.Where(p => p != a && p != b && area.Contains(p))
            .SelectMany(p => new Rect[] { new(p.X - 28, p.Y - 28, 56, 56), new(p.X - StepX / 2, p.Y + 22, StepX, 24) }).ToList();

        (Point First, Point Second) best = default;
        var fewest = int.MaxValue;
        foreach (var bend in new double[] { 90, -90, 130, -130, 60, -60, 170, -170, 220, -220 })
        {
            var curve = (First: a + across * 0.1 + side * bend, Second: b - across * 0.1 + side * bend);
            var hits = Enumerable.Range(1, 39).Count(i => obstacles.Any(o => o.Contains(On(a, curve, b, i / 40.0))));
            if (_curves.Values.Any(c => Near(c.First, curve.First) || Near(c.First, curve.Second))) hits += 5;
            if (hits >= fewest) continue;
            (best, fewest) = (curve, hits);
            if (hits == 0) break;
        }
        return best;

        static bool Near(Point p, Point q) => Math.Abs(p.X - q.X) + Math.Abs(p.Y - q.Y) < 20;
    }

    private static Point On(Point a, (Point First, Point Second) curve, Point b, double t)
    {
        var u = 1 - t;
        double At(double p, double q, double r, double s) => u * u * u * p + 3 * u * u * t * q + 3 * u * t * t * r + t * t * t * s;
        return new(At(a.X, curve.First.X, curve.Second.X, b.X), At(a.Y, curve.First.Y, curve.Second.Y, b.Y));
    }

    private Point Screen(Point p) => new(p.X * _zoom + _pan.X, p.Y * _zoom + _pan.Y);

    /// <summary>A point on the drawn line of a link, for tests.</summary>
    public Point PointOn(LinkDef link, double t)
    {
        var (a, b) = (_places[link.From], _places[link.To]);
        return Screen(_curves.TryGetValue(link, out var curve) ? On(a, curve, b, t) : a + (b - a) * t);
    }

    private void Fit()
    {
        if (_places.Count == 0 || Bounds.Width < 10) return;
        var (width, height) = (_places.Values.Max(p => p.X) + StepX, _places.Values.Max(p => p.Y) + StepY);
        _zoom = Math.Clamp(Math.Min(Bounds.Width / width, (Bounds.Height - LegendHeight) / height), 0.02, 1.4);
        _pan = new((Bounds.Width - width * _zoom) / 2 + StepX / 2 * _zoom, (Bounds.Height - LegendHeight - height * _zoom) / 2 + StepY / 2 * _zoom - 8 * _zoom);
        _fitted = true;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        _fitted = false;
    }

    public override void Render(DrawingContext c)
    {
        Place();
        if (!_fitted) Fit();
        Targets.Clear();
        _ports.Clear();
        c.FillRectangle(Brushes.Transparent, new(Bounds.Size));
        if (_places.Count == 0)
        {
            DrawStart(c);
            return;
        }

        var view = new Rect(Bounds.Size).Inflate(80);
        foreach (var link in State.Config.Links)
        {
            if (!_places.TryGetValue(link.From, out var from) || !_places.TryGetValue(link.To, out var to)) continue;
            var (a, b) = (Screen(from), Screen(to));
            if (!view.Intersects(new Rect(a, b).Normalize().Inflate(1))) continue;
            var pen = new Pen(State.LinkBrush(link), Math.Max(1, 2 * _zoom), _tree.Contains(link) ? null : DashStyle.Dash);
            if (!_curves.TryGetValue(link, out var bends)) c.DrawLine(pen, a, b);
            else
            {
                var curve = new StreamGeometry();
                using (var g = curve.Open())
                {
                    g.BeginFigure(a, false);
                    g.CubicBezierTo(Screen(bends.First), Screen(bends.Second), b);
                    g.EndFigure(false);
                }
                c.DrawGeometry(null, pen, curve);
            }
        }

        // Labels of second paths can move along their curve, so they come last and make room for the others.
        foreach (var link in State.Config.Links.Where(l => _places.ContainsKey(l.From) && _places.ContainsKey(l.To)).OrderBy(l => _curves.ContainsKey(l)))
            AddPorts(link, Screen(_places[link.From]), Screen(_places[link.To]));

        if (_looseTop is { } loose)
        {
            var line = Screen(new(0, loose - 62)).Y;
            c.DrawLine(new Pen(Palette.Line, 1), new(12, line), new(Bounds.Width - 12, line));
            c.DrawText(Text("Not connected to a known switch", 12, Palette.Muted), new(12, line + 4));
        }
        foreach (var (id, place) in _places)
        {
            var p = Screen(place);
            if (view.Contains(p) && State.Devices.TryGetValue(id, out var d)) DrawDevice(c, d, p, _zoom);
        }

        // Labels come last, so that neither lines nor icons cover them.
        foreach (var (port, at) in _ports)
        {
            var text = Text(port, Math.Clamp(12 * _zoom, 9, 13), Palette.Text);
            var box = new Rect(at.X - text.Width / 2 - 4, at.Y - text.Height / 2 - 1, text.Width + 8, text.Height + 2);
            c.DrawRectangle(Palette.Background, new Pen(Palette.Line, 1), new RoundedRect(box, 3));
            c.DrawText(text, new(box.X + 4, box.Y + 1));
        }
        DrawLegend(c);
    }

    private void DrawDevice(DrawingContext c, DeviceStatus d, Point p, double zoom)
    {
        var size = Math.Max(5, Icon * zoom);
        var area = new Rect(p.X - size / 2, p.Y - size / 2, size, size);
        Targets.Add((area.Inflate(8 * zoom), d.Id));
        c.DrawRectangle(Palette.Panel, new Pen(State.StatusBrush(d), Math.Max(1, 2 * zoom)), new RoundedRect(area.Inflate(6 * zoom), 6 * zoom));
        DrawIcon(c, d.Icon, area, State.StatusBrush(d));
        if (zoom < 0.45) return;
        var name = Text(d.Name, 12 * Math.Min(1, zoom + 0.15), Palette.Text, StepX * zoom);
        var label = new Rect(p.X - name.Width / 2, area.Bottom + 9 * zoom, name.Width, name.Height);
        c.FillRectangle(Palette.Panel, label.Inflate(new Thickness(3, 0)));
        c.DrawText(name, label.TopLeft);
    }

    /// <summary>What a new installation shows: the devices known so far, and what to do next.</summary>
    private void DrawStart(DrawingContext c)
    {
        var devices = State.Matching(_widget.Match).ToList();
        var text = Text(StartHint(devices.Count), 15, Palette.Text, Bounds.Width - 20);
        var middle = Bounds.Center - Bounds.Position;
        c.DrawText(text, new(middle.X - text.Width / 2, Math.Max(8, middle.Y - 90)));

        var shown = devices.Take(Math.Max(1, (int)(Bounds.Width / (StepX + 20)))).ToList();
        for (var i = 0; i < shown.Count; i++)
            DrawDevice(c, shown[i], new(middle.X + (i - (shown.Count - 1) / 2.0) * (StepX + 20), middle.Y), 1);
    }

    private string StartHint(int devices) =>
        State.Devices.Count == 0 ? State.Role < Role.Engineer ? "No devices yet." : "No devices yet. Open Devices and add your main switch."
        : devices == 0 ? "No devices match."
        : State.Role < Role.Engineer ? "No links are known yet. An engineer can find them with Discover on the page of a switch."
        : devices == 1 ? "Only one device so far. Click it and choose Discover to find the rest."
        : "No links are known yet. Click a switch and choose Discover to find how everything is connected.";

    private void AddPorts(LinkDef link, Point a, Point b)
    {
        // Further out, labels would only cover each other. Zooming in brings them back.
        if (!_widget.ShowPorts || _zoom < 0.4) return;

        Point At(bool atA)
        {
            var (near, far) = atA ? (a, b) : (b, a);
            if (_tree.Contains(link))
            {
                // Below a device its name is in the way, so the label sits further out than above one.
                var distance = (far.Y > near.Y ? 66 : 40) * _zoom;
                return near + (far - near) * Math.Min(0.5, distance / Math.Max(1, Math.Abs(far.Y - near.Y)));
            }

            // The first place that covers neither the name of the device nor another label.
            var device = Screen(_places[atA ? link.From : link.To]);
            var name = new Rect(device.X - 80 * _zoom, device.Y + 10 * _zoom, 160 * _zoom, 50 * _zoom);
            return new[] { 0.2, 0.25, 0.3, 0.35, 0.4, 0.45 }.Select(t => PointOn(link, atA ? t : 1 - t)).Cast<Point?>()
                    .FirstOrDefault(p => !name.Contains(p!.Value) && !_ports.Any(o => Math.Abs(o.At.X - p.Value.X) < 36 * _zoom && Math.Abs(o.At.Y - p.Value.Y) < 20 * _zoom))
                ?? PointOn(link, atA ? 0.45 : 0.55);
        }

        if (link.FromPort.Length > 0) _ports.Add((link.FromPort, At(true)));
        if (link.ToPort.Length > 0) _ports.Add((link.ToPort, At(false)));
    }

    private void DrawLegend(DrawingContext c)
    {
        var y = Bounds.Height - LegendHeight / 2;
        var x = 8.0;
        c.FillRectangle(Palette.Panel, new(0, Bounds.Height - LegendHeight, Bounds.Width, LegendHeight));
        Entry("Up", new Pen(Palette.Ok, 2));
        Entry("Device or port down", new Pen(Palette.Down, 2));
        Entry("Unknown", new Pen(Palette.Unknown, 2));
        if (State.Config.Links.Any(l => _places.ContainsKey(l.From) && _places.ContainsKey(l.To) && !_tree.Contains(l)))
            Entry("Dashed: closes a loop (second path)", new Pen(Palette.Muted, 2, DashStyle.Dash));

        void Entry(string text, Pen pen)
        {
            c.DrawLine(pen, new(x, y), new(x + 28, y));
            var label = Text(text, 12, Palette.Muted);
            c.DrawText(label, new(x + 34, y - label.Height / 2));
            x += label.Width + 58;
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        _press = e.GetPosition(this);
        _panAtPress = _pan;
        _dragged = false;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (_press is { } press && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            var moved = e.GetPosition(this) - press;
            if (Math.Abs(moved.X) + Math.Abs(moved.Y) > 5) _dragged = true;
            if (_dragged)
            {
                _pan = _panAtPress + moved;
                InvalidateVisual();
                return;
            }
        }
        base.OnPointerMoved(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        _press = null;
        if (_dragged) e.Handled = true;
        base.OnPointerReleased(e);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        var at = e.GetPosition(this);
        var zoom = Math.Clamp(_zoom * Math.Pow(1.15, e.Delta.Y), 0.02, 4);
        _pan = (Vector)at - ((Vector)at - _pan) * (zoom / _zoom);
        _zoom = zoom;
        e.Handled = true;
        InvalidateVisual();
    }
}

/// <summary>Site map with stations, their device icons, and vehicles moving along the guideway.</summary>
public sealed class SystemMap(AppState state, ViewDef view) : DeviceDrawing(state)
{
    public override void Render(DrawingContext c)
    {
        Targets.Clear();
        c.FillRectangle(Palette.Panel, new(Bounds.Size));
        var scale = Math.Min(Bounds.Width / view.Width, Bounds.Height / view.Height);
        var offset = new Point((Bounds.Width - view.Width * scale) / 2, (Bounds.Height - view.Height * scale) / 2);
        Point Screen(double x, double y) => new(offset.X + x * scale, offset.Y + y * scale);

        foreach (var path in view.Paths)
        {
            var points = path.Points.Select(p => Screen(p[0], p[1])).ToList();
            c.DrawGeometry(null, new Pen(State.Brush(path.Color), path.Thickness * scale, lineJoin: PenLineJoin.Round, lineCap: PenLineCap.Round),
                new PolylineGeometry(path.Closed ? [.. points, points[0]] : points, false));
        }

        foreach (var node in view.Nodes)
        {
            var center = Screen(node.X, node.Y);
            var devices = node.Device is not null
                ? State.Devices.TryGetValue(node.Device, out var single) ? [single] : []
                : State.Devices.Values.Where(d => d.Site == node.Site).OrderBy(d => d.Id, StringComparer.Ordinal).ToList();
            var label = Text(node.Label ?? (node.Site is not null ? State.SiteName(node.Site) : devices.FirstOrDefault()?.Name ?? node.Device!), 15, Palette.Text, bold: true);
            const double icon = 26, step = 36;
            var shown = devices.Take(8).ToList();
            var width = Math.Max(label.Width + 24, shown.Count * step + 12);
            var box = new Rect(center.X - width / 2, center.Y - 36, width, 72);
            c.DrawRectangle(Palette.PanelLight, new Pen(Palette.Line, 1), new RoundedRect(box, 8));
            c.DrawText(label, new(center.X - label.Width / 2, box.Y + 6));
            for (var i = 0; i < shown.Count; i++)
            {
                var area = new Rect(center.X - shown.Count * step / 2 + i * step + (step - icon) / 2, box.Y + 36, icon, icon);
                Targets.Add((area.Inflate(4), shown[i].Id));
                DrawIcon(c, shown[i].Icon, area, State.StatusBrush(shown[i]));
            }
            if (devices.Count > shown.Count) c.DrawText(Text($"+{devices.Count - shown.Count}", 11, Palette.Muted), new(box.Right - 22, box.Y + 6));
        }

        foreach (var layer in view.Vehicles)
        {
            if (view.Paths.FirstOrDefault(p => p.Id == layer.Path) is not { } path) continue;
            foreach (var d in State.Matching(layer.Match))
            {
                if (d.Values.FirstOrDefault(v => v.Metric == layer.PositionMetric) is not { } position) continue;
                var (x, y) = Along(path, position.Value / layer.PositionMax);
                var at = Screen(x, y);
                var area = new Rect(at.X - 17, at.Y - 17, 34, 34);
                Targets.Add((area, d.Id));
                c.DrawEllipse(Palette.Background, new Pen(State.StatusBrush(d), 3), area);
                DrawIcon(c, d.Icon, area.Deflate(7), State.StatusBrush(d));
                var name = Text(d.Connected == true ? d.Name : d.Name + " (last position)", 12, Palette.Text);
                var tag = new Rect(at.X - name.Width / 2 - 5, at.Y - 37, name.Width + 10, 18);
                c.DrawRectangle(Palette.Background, null, new RoundedRect(tag, 4));
                c.DrawText(name, new(tag.X + 5, tag.Y + 1));
            }
        }
    }

    /// <summary>Point at a fraction of the whole path's length.</summary>
    internal static (double X, double Y) Along(MapPathDef path, double fraction)
    {
        var points = path.Points.Select(p => (X: p[0], Y: p[1])).ToList();
        if (path.Closed) points.Add(points[0]);
        var lengths = points.Zip(points.Skip(1), (a, b) => Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Y - a.Y, 2))).ToList();
        var left = Math.Clamp(fraction, 0, 1) * lengths.Sum();
        for (var i = 0; i < lengths.Count; i++)
        {
            if (left > lengths[i] && i < lengths.Count - 1)
            {
                left -= lengths[i];
                continue;
            }
            var t = lengths[i] == 0 ? 0 : Math.Min(1, left / lengths[i]);
            return (points[i].X + (points[i + 1].X - points[i].X) * t, points[i].Y + (points[i + 1].Y - points[i].Y) * t);
        }
        return points[^1];
    }
}
